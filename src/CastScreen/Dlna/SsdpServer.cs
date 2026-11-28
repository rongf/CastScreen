using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using CastScreen.Core;

namespace CastScreen.Dlna;

/// <summary>SSDP：在局域网中广播本设备，并响应手机端的 M-SEARCH 搜索。</summary>
public sealed class SsdpServer : IDisposable
{
    private static readonly IPAddress Group = IPAddress.Parse("239.255.255.250");
    private static readonly IPEndPoint GroupEp = new(Group, 1900);

    private readonly string _uuid;
    private readonly Func<int> _port;
    private UdpClient? _listener;
    private CancellationTokenSource? _cts;

    public SsdpServer(string uuid, Func<int> httpPort)
    {
        _uuid = uuid;
        _port = httpPort;
    }

    private string Location(IPAddress ip) => $"http://{ip}:{_port()}/description.xml";

    /// <summary>需要通告的 (NT/ST, USN) 组合。</summary>
    private IEnumerable<(string Nt, string Usn)> Targets()
    {
        var udn = $"uuid:{_uuid}";
        yield return ("upnp:rootdevice", $"{udn}::upnp:rootdevice");
        yield return (udn, udn);
        yield return (DlnaDescriptions.DeviceType, $"{udn}::{DlnaDescriptions.DeviceType}");
        foreach (var s in DlnaDescriptions.ServiceTypes) yield return (s, $"{udn}::{s}");
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new UdpClient(AddressFamily.InterNetwork);
        _listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Client.Bind(new IPEndPoint(IPAddress.Any, 1900));
        foreach (var (ip, _) in LocalAddresses())
        {
            try { _listener.JoinMulticastGroup(Group, ip); }
            catch (Exception ex) { Log.Warn($"SSDP 无法在 {ip} 上加入组播：{ex.Message}"); }
        }
        _ = ReceiveLoop(_cts.Token);
        _ = NotifyLoop(_cts.Token);
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _listener!.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            var text = Encoding.UTF8.GetString(r.Buffer);
            if (!text.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase)) continue;

            var headers = ParseHeaders(text);
            if (!headers.TryGetValue("ST", out var st)) continue;
            int mx = headers.TryGetValue("MX", out var mxText) && int.TryParse(mxText, out var m) ? Math.Clamp(m, 1, 5) : 1;
            _ = RespondAsync(r.RemoteEndPoint, st, mx, ct);
        }
    }

    private async Task RespondAsync(IPEndPoint remote, string st, int mx, CancellationToken ct)
    {
        var matches = Targets().Where(t => st == "ssdp:all" || string.Equals(t.Nt, st, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return;

        var local = PickLocalAddress(remote.Address);
        if (local == null) return;

        try
        {
            // 按 MX 随机延迟，避免网络风暴（最多 1 秒，保证响应快）
            await Task.Delay(Random.Shared.Next(0, Math.Min(mx, 1) * 1000), ct);
            foreach (var (nt, usn) in matches)
            {
                var msg =
                    "HTTP/1.1 200 OK\r\n" +
                    "CACHE-CONTROL: max-age=1800\r\n" +
                    $"DATE: {DateTime.UtcNow:R}\r\n" +
                    "EXT:\r\n" +
                    $"LOCATION: {Location(local)}\r\n" +
                    $"SERVER: {DlnaDescriptions.ServerHeader}\r\n" +
                    $"ST: {nt}\r\n" +
                    $"USN: {usn}\r\n\r\n";
                var bytes = Encoding.UTF8.GetBytes(msg);
                await _listener!.SendAsync(bytes, bytes.Length, remote);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task NotifyLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            SendNotify("ssdp:alive");
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void SendNotify(string nts)
    {
        foreach (var (ip, _) in LocalAddresses())
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(ip, 0));
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ip.GetAddressBytes());
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                foreach (var (nt, usn) in Targets())
                {
                    var msg =
                        "NOTIFY * HTTP/1.1\r\n" +
                        "HOST: 239.255.255.250:1900\r\n" +
                        "CACHE-CONTROL: max-age=1800\r\n" +
                        $"LOCATION: {Location(ip)}\r\n" +
                        $"NT: {nt}\r\n" +
                        $"NTS: {nts}\r\n" +
                        $"SERVER: {DlnaDescriptions.ServerHeader}\r\n" +
                        $"USN: {usn}\r\n\r\n";
                    var bytes = Encoding.UTF8.GetBytes(msg);
                    udp.Send(bytes, bytes.Length, GroupEp);
                }
            }
            catch (SocketException ex)
            {
                Log.Warn($"SSDP 通告失败（{ip}）：{ex.Message}");
            }
        }
    }

    /// <summary>选择与对方处于同一网段的本机地址，保证 LOCATION 对方可以访问。</summary>
    private static IPAddress? PickLocalAddress(IPAddress remote)
    {
        var all = LocalAddresses().ToList();
        var rb = remote.GetAddressBytes();
        foreach (var (ip, mask) in all)
        {
            var ib = ip.GetAddressBytes();
            var mb = mask.GetAddressBytes();
            bool same = true;
            for (int i = 0; i < 4; i++)
                if ((ib[i] & mb[i]) != (rb[i] & mb[i])) { same = false; break; }
            if (same) return ip;
        }
        return all.Select(a => a.Ip).FirstOrDefault();
    }

    public static IEnumerable<(IPAddress Ip, IPAddress Mask)> LocalAddresses()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (!ni.SupportsMulticast) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (ua.Address.ToString().StartsWith("169.254.")) continue;
                yield return (ua.Address, ua.IPv4Mask);
            }
        }
    }

    private static Dictionary<string, string> ParseHeaders(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split("\r\n").Skip(1))
        {
            int c = line.IndexOf(':');
            if (c > 0) d[line[..c].Trim()] = line[(c + 1)..].Trim().Trim('"');
        }
        return d;
    }

    public void Dispose()
    {
        try { SendNotify("ssdp:byebye"); } catch { }
        _cts?.Cancel();
        _listener?.Dispose();
    }
}
