using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using CastScreen.Core;

namespace CastScreen.AirPlay.Native;

/// <summary>一个 DNS-SD 服务：实例名、类型（如 _airplay._tcp）、端口、TXT 记录。</summary>
public sealed record MdnsService(string Instance, string Type, int Port, IReadOnlyList<KeyValuePair<string, string>> Txt);

/// <summary>
/// 极简 mDNS / DNS-SD 应答器（RFC 6762/6763），代替 Apple Bonjour 服务。
/// 只做"发布"：响应 PTR / SRV / TXT / A 查询，启动时主动通告，停止时发送 goodbye。
/// 回答按收到查询的网卡给出该网卡的 IP，避免手机拿到连不上的地址（如虚拟网卡）。
/// </summary>
public sealed class MdnsResponder : IDisposable
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private const int Port = 5353;
    private const ushort TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeSrv = 33, TypeAny = 255;
    private const uint Ttl = 120, HostTtl = 120;

    private readonly string _hostName; // 例如 CastScreen-1A2B3C.local
    private readonly List<MdnsService> _services;
    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private readonly object _sendLock = new();

    public MdnsResponder(string hostLabel, IEnumerable<MdnsService> services)
    {
        _hostName = hostLabel + ".local";
        // 实例名在这里统一处理一次，广播和应答查询都用同一个名字（否则名字过长时手机查询的名字对不上）
        _services = services.Select(s => s with { Instance = FitLabel(s.Instance) }).ToList();
    }

    /// <summary>
    /// DNS 标签最长 63 字节（UTF-8）：按字符边界截断，不会切断汉字。
    /// </summary>
    public static string FitLabel(string label)
    {
        if (Encoding.UTF8.GetByteCount(label) <= 63) return label;
        var sb = new StringBuilder();
        int bytes = 0;
        foreach (var rune in label.EnumerateRunes())
        {
            int n = rune.Utf8SequenceLength;
            if (bytes + n > 63) break;
            sb.Append(rune.ToString());
            bytes += n;
        }
        return sb.ToString().TrimEnd();
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        _socket.Bind(new IPEndPoint(IPAddress.Any, Port));

        foreach (var nic in Interfaces())
        {
            try { _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, nic.Ip)); }
            catch (SocketException ex) { Log.Warn($"mDNS 无法在 {nic.Ip} 加入组播：{ex.Message}"); }
        }

        _ = ReceiveLoop(_cts.Token);
        _ = AnnounceLoop(_cts.Token);
    }

    // ================= 收包 / 应答 =================

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[9000];
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveMessageFromResult r;
            try { r = await _socket!.ReceiveMessageFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            try { HandleQuery(buffer.AsSpan(0, r.ReceivedBytes).ToArray(), (IPEndPoint)r.RemoteEndPoint, r.PacketInformation.Interface); }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidDataException) { /* 畸形包忽略 */ }
        }
    }

    private void HandleQuery(byte[] packet, IPEndPoint from, int ifIndex)
    {
        if (packet.Length < 12) return;
        ushort id = BinaryPrimitives.ReadUInt16BigEndian(packet);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));
        if ((flags & 0x8000) != 0) return; // 是应答，不是查询
        int qd = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4));

        var nic = Interfaces().FirstOrDefault(n => n.Index == ifIndex);
        if (nic.Ip == null) nic = Interfaces().FirstOrDefault(n => SameSubnet(n, from.Address));
        if (nic.Ip == null) return;

        int pos = 12;
        var answers = new List<Record>();
        bool unicast = from.Port != Port;
        for (int i = 0; i < qd; i++)
        {
            var name = ReadName(packet, ref pos);
            ushort qtype = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos));
            ushort qclass = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos + 2));
            pos += 4;
            if ((qclass & 0x8000) != 0) unicast = true; // QU 位
            answers.AddRange(Answer(name, qtype, nic.Ip));
        }
        if (answers.Count == 0) return;

        // 补充记录：PTR 的回答附带 SRV/TXT/A，方便手机一次拿全
        var extra = new List<Record>();
        foreach (var a in answers.Where(a => a.Type == TypePtr).ToList())
        {
            var svc = _services.FirstOrDefault(s => FullName(s) == a.PtrTarget);
            if (svc != null) extra.AddRange(ServiceRecords(svc, nic.Ip));
        }
        extra.RemoveAll(e => answers.Any(a => a.Name == e.Name && a.Type == e.Type));

        var response = BuildPacket(unicast && from.Port != Port ? id : (ushort)0, answers, extra.DistinctBy(e => (e.Name, e.Type)).ToList());
        Send(response, unicast ? from : new IPEndPoint(Group, Port), nic.Ip);
    }

    private IEnumerable<Record> Answer(string name, ushort qtype, IPAddress ip)
    {
        bool want(ushort t) => qtype == t || qtype == TypeAny;
        name = name.ToLowerInvariant();

        if (name == "_services._dns-sd._udp.local" && want(TypePtr))
            foreach (var t in _services.Select(s => s.Type).Distinct())
                yield return Record.Ptr(name, t + ".local", Ttl);

        foreach (var s in _services)
        {
            var typeName = (s.Type + ".local").ToLowerInvariant();
            if (name == typeName && want(TypePtr)) yield return Record.Ptr(s.Type + ".local", FullName(s), Ttl);
            if (name == FullName(s).ToLowerInvariant())
            {
                if (want(TypeSrv)) yield return Record.Srv(FullName(s), _hostName, (ushort)s.Port, Ttl);
                if (want(TypeTxt)) yield return Record.Txt(FullName(s), s.Txt, Ttl);
            }
        }

        if (name == _hostName.ToLowerInvariant() && want(TypeA)) yield return Record.A(_hostName, ip, HostTtl);
    }

    private IEnumerable<Record> ServiceRecords(MdnsService s, IPAddress ip)
    {
        yield return Record.Srv(FullName(s), _hostName, (ushort)s.Port, Ttl);
        yield return Record.Txt(FullName(s), s.Txt, Ttl);
        yield return Record.A(_hostName, ip, HostTtl);
    }

    private static string FullName(MdnsService s) => $"{s.Instance}.{s.Type}.local";

    // ================= 主动通告 =================

    private async Task AnnounceLoop(CancellationToken ct)
    {
        // RFC 6762：启动时至少通告两次，间隔 1 秒；之后定期刷新
        int[] delays = [0, 1000, 2000, 60000];
        int i = 0;
        while (!ct.IsCancellationRequested)
        {
            Announce(Ttl);
            try { await Task.Delay(delays[Math.Min(i++, delays.Length - 1)], ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Announce(uint ttl)
    {
        foreach (var nic in Interfaces())
        {
            var records = new List<Record>();
            foreach (var s in _services)
            {
                records.Add(Record.Ptr(s.Type + ".local", FullName(s), ttl));
                records.Add(Record.Srv(FullName(s), _hostName, (ushort)s.Port, ttl));
                records.Add(Record.Txt(FullName(s), s.Txt, ttl));
            }
            records.Add(Record.A(_hostName, nic.Ip, ttl));
            Send(BuildPacket(0, records, []), new IPEndPoint(Group, Port), nic.Ip);
        }
    }

    private void Send(byte[] packet, IPEndPoint to, IPAddress viaInterface)
    {
        lock (_sendLock)
        {
            try
            {
                if (to.Address.Equals(Group))
                    _socket!.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, viaInterface.GetAddressBytes());
                _socket!.SendTo(packet, to);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }
    }

    // ================= DNS 编码 =================

    private sealed record Record(string Name, ushort Type, uint Ttl, byte[] RData, bool CacheFlush, string? PtrTarget = null)
    {
        public static Record Ptr(string name, string target, uint ttl) => new(name, TypePtr, ttl, EncodeName(target), false, target);

        public static Record Srv(string name, string host, ushort port, uint ttl)
        {
            var ms = new MemoryStream();
            ms.Write([0, 0, 0, 0, (byte)(port >> 8), (byte)port]); // 优先级、权重、端口
            ms.Write(EncodeName(host));
            return new(name, TypeSrv, ttl, ms.ToArray(), true);
        }

        public static Record Txt(string name, IEnumerable<KeyValuePair<string, string>> txt, uint ttl)
        {
            var ms = new MemoryStream();
            foreach (var (k, v) in txt)
            {
                var b = Encoding.UTF8.GetBytes($"{k}={v}");
                ms.WriteByte((byte)Math.Min(255, b.Length));
                ms.Write(b, 0, Math.Min(255, b.Length));
            }
            if (ms.Length == 0) ms.WriteByte(0);
            return new(name, TypeTxt, ttl, ms.ToArray(), true);
        }

        public static Record A(string name, IPAddress ip, uint ttl) => new(name, TypeA, ttl, ip.GetAddressBytes(), true);
    }

    private static byte[] BuildPacket(ushort id, List<Record> answers, List<Record> additional)
    {
        var ms = new MemoryStream();
        Span<byte> h = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(h, id);
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], 0x8400); // 应答 + 权威
        BinaryPrimitives.WriteUInt16BigEndian(h[6..], (ushort)answers.Count);
        BinaryPrimitives.WriteUInt16BigEndian(h[10..], (ushort)additional.Count);
        ms.Write(h);
        Span<byte> f = stackalloc byte[10]; // 每条记录的固定字段，循环里复用
        foreach (var r in answers.Concat(additional))
        {
            ms.Write(EncodeName(r.Name));
            BinaryPrimitives.WriteUInt16BigEndian(f, r.Type);
            BinaryPrimitives.WriteUInt16BigEndian(f[2..], (ushort)(r.CacheFlush ? 0x8001 : 0x0001));
            BinaryPrimitives.WriteUInt32BigEndian(f[4..], r.Ttl);
            BinaryPrimitives.WriteUInt16BigEndian(f[8..], (ushort)r.RData.Length);
            ms.Write(f);
            ms.Write(r.RData);
        }
        return ms.ToArray();
    }

    /// <summary>名称编码：第一个点之前是实例名（可含空格、点号以外的任意字符），其余按点分段。</summary>
    private static byte[] EncodeName(string name)
    {
        var ms = new MemoryStream();
        foreach (var label in SplitLabels(name))
        {
            var b = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)Math.Min(63, b.Length));
            ms.Write(b, 0, Math.Min(63, b.Length));
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    /// <summary>服务实例名里可能有点号，按已知服务类型切分，其余正常按点切分。</summary>
    private static IEnumerable<string> SplitLabels(string name)
    {
        int idx = name.IndexOf("._", StringComparison.Ordinal);
        if (idx > 0 && !name.StartsWith('_'))
        {
            yield return name[..idx];
            foreach (var l in name[(idx + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries)) yield return l;
        }
        else
        {
            foreach (var l in name.Split('.', StringSplitOptions.RemoveEmptyEntries)) yield return l;
        }
    }

    private static string ReadName(byte[] p, ref int pos)
    {
        var labels = new List<string>();
        int jumps = 0, cur = pos;
        bool jumped = false;
        while (true)
        {
            int len = p[cur];
            if (len == 0) { cur++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                int ptr = ((len & 0x3F) << 8) | p[cur + 1];
                if (!jumped) pos = cur + 2;
                jumped = true;
                cur = ptr;
                if (++jumps > 20) throw new InvalidDataException("名称压缩循环");
                continue;
            }
            labels.Add(Encoding.UTF8.GetString(p, cur + 1, len));
            cur += len + 1;
        }
        if (!jumped) pos = cur;
        return string.Join('.', labels);
    }

    // ================= 网卡 =================

    private readonly record struct Nic(int Index, IPAddress Ip, IPAddress Mask);

    private static List<Nic>? _nicCache;
    private static DateTime _nicCacheTime;

    /// <summary>可用的 IPv4 网卡（缓存 10 秒，避免每个包都枚举网卡）。</summary>
    private static List<Nic> Interfaces()
    {
        if (_nicCache != null && DateTime.UtcNow - _nicCacheTime < TimeSpan.FromSeconds(10)) return _nicCache;
        var list = new List<Nic>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || !ni.SupportsMulticast) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try
            {
                var props = ni.GetIPProperties();
                var v4 = props.GetIPv4Properties(); // 未启用 IPv4 的网卡会抛异常
                if (v4 == null) continue;
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.Address.ToString().StartsWith("169.254.")) continue;
                    list.Add(new Nic(v4.Index, ua.Address, ua.IPv4Mask));
                }
            }
            catch (NetworkInformationException)
            {
            }
        }
        _nicCache = list;
        _nicCacheTime = DateTime.UtcNow;
        return list;
    }

    private static bool SameSubnet(Nic n, IPAddress other)
    {
        var a = n.Ip.GetAddressBytes(); var b = other.GetAddressBytes(); var m = n.Mask.GetAddressBytes();
        for (int i = 0; i < 4; i++) if ((a[i] & m[i]) != (b[i] & m[i])) return false;
        return true;
    }

    public void Dispose()
    {
        try { Announce(0); } catch { } // goodbye：TTL=0
        _cts?.Cancel();
        _socket?.Dispose();
    }
}
