using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CastScreen.AirPlay.FairPlay;
using CastScreen.Core;

namespace CastScreen.AirPlay.Native;

/// <summary>媒体去向：由播放端实现（打包成 MKV 交给 VLC 播放）。</summary>
public interface IAirPlaySink
{
    /// <summary>新的镜像 / 音频会话开始（同一时间只保留一个会话）。</summary>
    void SessionStarted(string sessionId, string deviceName, bool mirroring);
    void VideoCodec(byte[] avcC, byte[] sps, byte[] pps, int width, int height);
    void VideoFrame(byte[] avccNals, long micros, bool keyframe);
    void AudioFormat(int compressionType, int samplesPerFrame);
    void AudioFrame(byte[] frame, long micros);
    /// <summary>音量（dB，-30 ~ 0；-144 表示静音）。</summary>
    void SetVolume(double db);
    void MirrorStreamClosed();
    void SessionEnded(string sessionId);
}

public sealed record AirPlayConfig(string Name, string DeviceId, byte[] KeySeed, int Width, int Height, int MaxFps);

/// <summary>
/// AirPlay 接收端：mDNS 广播 + RTSP 控制连接（端口 7000）。
/// 协议参考了开源的 UxPlay / RPiPlay / airplayreceiver 等实现。
/// </summary>
public sealed class AirPlayServer : IDisposable
{
    public const ulong Features = 0x5A7FFEE6; // 与 UxPlay 一致：屏幕镜像 + 音频，支持传统配对
    public const string Model = "AppleTV3,2";
    public const string SourceVersion = "220.68";
    private const string DisplayUuid = "e0ff8a27-6738-3d56-8a16-cc53aacee925";
    private const string Pi = "2e388006-13ba-4041-9a67-25dd4a43d536";

    private readonly AirPlayConfig _config;
    private readonly IAirPlaySink _sink;
    private readonly AirPlayIdentity _identity;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private MdnsResponder? _mdns;
    private readonly List<RtspConnection> _connections = [];

    public int Port { get; private set; }

    public AirPlayServer(AirPlayConfig config, IAirPlaySink sink)
    {
        _config = config;
        _sink = sink;
        _identity = new AirPlayIdentity(config.KeySeed);
    }

    public void Start()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, 7000);
            _listener.Start();
        }
        catch (SocketException)
        {
            Log.Warn("端口 7000 被占用，AirPlay 改用随机端口");
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoop(_cts.Token);

        var hex = _config.DeviceId.Replace(":", "");
        _mdns = new MdnsResponder($"CastScreen-{hex[^6..]}",
        [
            new MdnsService($"{hex}@{_config.Name}", "_raop._tcp", Port, RaopTxt()),
            new MdnsService(_config.Name, "_airplay._tcp", Port, AirPlayTxt())
        ]);
        _mdns.Start();
        Log.Info($"AirPlay 已启动：\"{_config.Name}\" 端口 {Port}");
    }

    private List<KeyValuePair<string, string>> AirPlayTxt() =>
    [
        new("deviceid", _config.DeviceId),
        new("features", $"0x{Features:X},0x0"),
        new("flags", "0x4"),
        new("model", Model),
        new("pk", Convert.ToHexStringLower(_identity.PublicKey)),
        new("pi", Pi),
        new("srcvers", SourceVersion),
        new("vv", "2"),
    ];

    private List<KeyValuePair<string, string>> RaopTxt() =>
    [
        new("ch", "2"), new("cn", "0,1,2,3"), new("da", "true"), new("et", "0,3,5"), new("vv", "2"),
        new("ft", $"0x{Features:X},0x0"), new("am", Model), new("md", "0,1,2"), new("rhd", "5.6.0.0"),
        new("pw", "false"), new("sf", "0x4"), new("sr", "44100"), new("ss", "16"), new("sv", "false"),
        new("tp", "UDP"), new("txtvers", "1"), new("vs", SourceVersion), new("vn", "65537"),
        new("pk", Convert.ToHexStringLower(_identity.PublicKey)),
    ];

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(ct); }
            catch { break; }
            lock (_connections)
            {
                if (_connections.Count >= MaxConnections)
                {
                    // 正常只有一两个连接（发送端 + 偶尔的探测）；太多说明有人在占用资源
                    client.Dispose();
                    continue;
                }
            }
            var conn = new RtspConnection(this, client);
            lock (_connections) _connections.Add(conn);
            _ = Task.Run(async () =>
            {
                await conn.Run(ct);
                lock (_connections) _connections.Remove(conn);
            }, ct);
        }
    }

    private const int MaxConnections = 32;

    /// <summary>新会话开始时断开其它正在投屏的连接（同一时间只显示一路，新的替换旧的）。</summary>
    private void EndOtherSessions(RtspConnection current)
    {
        List<RtspConnection> others;
        lock (_connections) others = _connections.Where(c => c != current && c.HasSession).ToList();
        foreach (var c in others)
        {
            Log.Info("有新设备开始投屏，断开之前的投屏");
            c.Dispose();
        }
    }

    /// <summary>结束当前所有会话（用户关闭了播放窗口）。</summary>
    public void DisconnectAll()
    {
        lock (_connections)
            foreach (var c in _connections) c.Dispose();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _mdns?.Dispose();
        DisconnectAll();
    }

    // ======================================================================
    // 单个 RTSP 连接（一个连接就是一个会话，配对 / FairPlay 状态都跟着连接走）
    // ======================================================================

    private sealed class RtspConnection(AirPlayServer server, TcpClient client) : IDisposable
    {
        private readonly string _sessionId = Guid.NewGuid().ToString("N")[..8];
        private readonly IPAddress _remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        private readonly PairVerify _pair = new();
        private readonly OmgHax _fairPlay = new();
        private byte[]? _fpKeyMsg;
        private byte[]? _aesKey;
        private byte[]? _aesIv;
        private string _deviceName = "iPhone";
        private bool _sessionStarted;
        private NtpTimingClient? _ntp;
        private MirrorReceiver? _mirror;
        private AudioReceiver? _audio;
        private bool _disposed;
        private bool _endOthers;            // 本次请求开始了新会话：处理完（释放锁后）再断开其它会话
        // 连接状态（会话、接收器）的锁：请求处理、Dispose 可能来自不同线程（UI 线程、其它连接）
        private readonly object _lock = new();

        private IAirPlaySink Sink => server._sink;

        public async Task Run(CancellationToken ct)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var reader = new BufferedReader(stream);
                while (!ct.IsCancellationRequested && !_disposed)
                {
                    // 还没开始投屏的连接 60 秒没有请求就断开（防止大量空闲连接占资源）；
                    // 投屏中发送端会定期发请求（如 /feedback），给足 10 分钟
                    RtspRequest? req;
                    using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        readCts.CancelAfter(_sessionStarted ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(60));
                        req = await reader.ReadRequest(readCts.Token);
                    }
                    if (req == null) break;
                    byte[] resp;
                    lock (_lock)
                    {
                        if (_disposed) break;
                        resp = Handle(req);
                    }
                    if (_endOthers)
                    {
                        _endOthers = false;
                        server.EndOtherSessions(this); // 不持有自己的锁：两个连接同时开始时不会互相等待
                    }
                    await stream.WriteAsync(resp, ct);
                    if (req.Method == "TEARDOWN" && req.Body.Length == 0) break;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex)
            {
                Log.Error($"AirPlay 连接出错：{ex.Message}");
            }
            finally
            {
                Dispose();
            }
        }

        private byte[] Handle(RtspRequest req)
        {
            var headers = new List<(string, string)>();
            int status = 200;
            string reason = "OK";
            byte[] body = [];
            string? contentType = null;

            try
            {
                switch (req.Method, req.Path)
                {
                    case ("GET", "/info"):
                        (body, contentType) = (Info(req), "application/x-apple-binary-plist");
                        break;
                    case ("POST", "/pair-setup"):
                        (body, contentType) = (server._identity.PublicKey, "application/octet-stream");
                        break;
                    case ("POST", "/pair-verify"):
                        (status, body) = PairVerifyStep(req.Body);
                        contentType = "application/octet-stream";
                        break;
                    case ("POST", "/fp-setup"):
                        (status, body) = FairPlaySetup(req.Body);
                        contentType = "application/octet-stream";
                        break;
                    case ("POST", "/feedback"):
                    case ("POST", "/audioMode"):
                        break;
                    case ("POST", "/pair-pin-start"):
                    case ("POST", "/pair-setup-pin"):
                        status = 501; reason = "Not Implemented";
                        Log.Warn("发送端请求 PIN 配对，暂不支持");
                        break;
                    case ("OPTIONS", _):
                        headers.Add(("Public", "SETUP, RECORD, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER"));
                        break;
                    case ("SETUP", _):
                        (status, body) = Setup(req);
                        if (body.Length > 0) contentType = "application/x-apple-binary-plist";
                        break;
                    case ("RECORD", _):
                        headers.Add(("Audio-Latency", "11025"));
                        headers.Add(("Audio-Jack-Status", "connected; type=analog"));
                        break;
                    case ("GET_PARAMETER", _):
                        if (Encoding.ASCII.GetString(req.Body).Contains("volume"))
                            (body, contentType) = (Encoding.ASCII.GetBytes("volume: 0.000000\r\n"), "text/parameters");
                        break;
                    case ("SET_PARAMETER", _):
                        SetParameter(req);
                        break;
                    case ("FLUSH", _):
                        break;
                    case ("TEARDOWN", _):
                        Teardown(req);
                        headers.Add(("Connection", "close"));
                        break;
                    default:
                        status = 501; reason = "Not Implemented";
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"AirPlay 处理 {req.Method} {req.Path} 失败：{ex.Message}");
                status = 500; reason = "Internal Server Error"; body = [];
            }

            if (status == 400) reason = "Bad Request";
            else if (status == 470) reason = "Connection Authorization Required";

            var sb = new StringBuilder();
            sb.Append($"{req.Protocol} {status} {reason}\r\n");
            if (req.CSeq != null) sb.Append($"CSeq: {req.CSeq}\r\n");
            sb.Append($"Server: AirTunes/{SourceVersion}\r\n");
            if (req.CSeq != null && req.Method != "RECORD") sb.Append("Audio-Jack-Status: connected; type=digital\r\n");
            foreach (var (k, v) in headers) sb.Append($"{k}: {v}\r\n");
            if (contentType != null) sb.Append($"Content-Type: {contentType}\r\n");
            sb.Append($"Content-Length: {body.Length}\r\n\r\n");
            return [.. Encoding.ASCII.GetBytes(sb.ToString()), .. body];
        }

        // ---------------- /info ----------------

        private byte[] Info(RtspRequest req)
        {
            var c = server._config;
            // 部分系统会带 qualifier 只要 TXT 记录
            if (req.Body.Length > 0 && TryReadPlist(req.Body) is { } q && q.TryGetValue("qualifier", out var ql) && ql is List<object?> list)
            {
                if (list.Contains("txtAirPlay"))
                    return BinaryPlist.Write(new Dictionary<string, object> { ["txtAirPlay"] = TxtBytes(server.AirPlayTxt()) });
                if (list.Contains("txtRAOP"))
                    return BinaryPlist.Write(new Dictionary<string, object> { ["txtRAOP"] = TxtBytes(server.RaopTxt()) });
            }

            var info = new Dictionary<string, object>
            {
                ["deviceID"] = c.DeviceId,
                ["macAddress"] = c.DeviceId,
                ["pk"] = server._identity.PublicKey,
                ["features"] = (long)Features,
                ["name"] = c.Name,
                ["pi"] = Pi,
                ["vv"] = 2,
                ["statusFlags"] = 68,
                ["keepAliveLowPower"] = true,
                ["sourceVersion"] = SourceVersion,
                ["keepAliveSendStatsAsBody"] = true,
                ["model"] = Model,
                ["audioLatencies"] = new List<object>
                {
                    new Dictionary<string, object> { ["type"] = 100, ["audioType"] = "default", ["inputLatencyMicros"] = 0, ["outputLatencyMicros"] = 0 },
                    new Dictionary<string, object> { ["type"] = 101, ["audioType"] = "default", ["inputLatencyMicros"] = 0, ["outputLatencyMicros"] = 0 },
                },
                ["audioFormats"] = new List<object>
                {
                    new Dictionary<string, object> { ["type"] = 100, ["audioInputFormats"] = 0x3fffffc, ["audioOutputFormats"] = 0x3fffffc },
                    new Dictionary<string, object> { ["type"] = 101, ["audioInputFormats"] = 0x3fffffc, ["audioOutputFormats"] = 0x3fffffc },
                },
                ["displays"] = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        ["uuid"] = DisplayUuid,
                        ["widthPhysical"] = 0,
                        ["heightPhysical"] = 0,
                        ["width"] = c.Width,
                        ["height"] = c.Height,
                        ["widthPixels"] = c.Width,
                        ["heightPixels"] = c.Height,
                        ["rotation"] = false,
                        ["refreshRate"] = 1.0 / 60,
                        ["maxFPS"] = c.MaxFps,
                        ["overscanned"] = false,
                        ["features"] = 14,
                    }
                },
            };
            return BinaryPlist.Write(info);
        }

        private static byte[] TxtBytes(List<KeyValuePair<string, string>> txt)
        {
            var ms = new MemoryStream();
            foreach (var (k, v) in txt)
            {
                var b = Encoding.UTF8.GetBytes($"{k}={v}");
                ms.WriteByte((byte)b.Length);
                ms.Write(b);
            }
            return ms.ToArray();
        }

        // ---------------- 配对 ----------------

        private (int, byte[]) PairVerifyStep(byte[] body)
        {
            if (body.Length < 4) return (400, []);
            if (body[0] == 1)
            {
                if (body.Length < 68) return (400, []);
                var reply = _pair.Step1(server._identity, body[4..36], body[36..68]);
                return (200, reply);
            }
            if (body.Length < 68) return (400, []);
            if (!_pair.Step2(body[4..68]))
            {
                Log.Warn("AirPlay 配对验证失败");
                return (470, []);
            }
            Log.Info($"AirPlay 配对成功（{_remote}）");
            return (200, []);
        }

        // ---------------- FairPlay ----------------

        private static readonly byte[] FpHeader = [0x46, 0x50, 0x4c, 0x59, 0x03, 0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x14];

        private (int, byte[]) FairPlaySetup(byte[] body)
        {
            if (body.Length == 16)
            {
                if (body[4] == 0x02)
                {
                    Log.Error("发送端使用 FairPlay v2，暂不支持");
                    return (501, []);
                }
                if (body[4] != 0x03 || body[14] >= 4) return (400, []);
                return (200, FairPlayReplies.Get(body[14]));
            }
            if (body.Length == 164)
            {
                if (body[4] != 0x03 || body[12] >= 4) return (400, []);
                _fpKeyMsg = body;
                return (200, [.. FpHeader, .. body[144..164]]);
            }
            return (400, []);
        }

        // ---------------- SETUP ----------------

        private (int, byte[]) Setup(RtspRequest req)
        {
            var plist = TryReadPlist(req.Body);
            if (plist == null) return (400, []);
            var response = new Dictionary<string, object>();

            if (plist.GetData("ekey") is { } ekey && plist.GetData("eiv") is { } eiv)
            {
                if (ekey.Length != 72 || eiv.Length != 16 || _fpKeyMsg == null) return (400, []);
                var fpKey = new byte[16];
                _fairPlay.DecryptAesKey((byte[])_fpKeyMsg.Clone(), ekey, fpKey);
                _aesKey = AirPlayKeys.SessionAesKey(fpKey, _pair.Verified ? _pair.SharedSecret : null);
                _aesIv = eiv;
                _deviceName = plist.GetString("name") ?? plist.GetString("model") ?? "iPhone";

                var timingPort = (int)(plist.GetLong("timingPort") ?? 0);
                _ntp?.Dispose();
                _ntp = new NtpTimingClient(_remote, timingPort);
                response["timingPort"] = _ntp.LocalPort;
                response["eventPort"] = 0;
                Log.Info($"AirPlay 会话建立：{_deviceName}（{_remote}）");
            }

            if (plist.TryGetValue("streams", out var so) && so is List<object?> streams)
            {
                if (_aesKey == null || _aesIv == null) return (400, []);
                var outStreams = new List<object>();
                foreach (var s in streams.OfType<Dictionary<string, object?>>())
                {
                    var type = s.GetLong("type");
                    if (type == 110)
                    {
                        EnsureSession(mirroring: true);
                        var connId = s.GetULong("streamConnectionID") ?? 0;
                        _mirror?.Dispose();
                        _mirror = new MirrorReceiver(_aesKey, connId, Sink);
                        outStreams.Add(new Dictionary<string, object> { ["dataPort"] = _mirror.Port, ["type"] = 110 });
                    }
                    else if (type == 96)
                    {
                        EnsureSession(mirroring: _mirror != null);
                        int ct = (int)(s.GetLong("ct") ?? 0);
                        int spf = (int)(s.GetLong("spf") ?? 0);
                        Log.Info($"AirPlay 音频格式：{AudioFormatName(ct)}");
                        Sink.AudioFormat(ct, spf);
                        _audio?.Dispose();
                        _audio = new AudioReceiver(_aesKey, _aesIv, Sink);
                        outStreams.Add(new Dictionary<string, object>
                        {
                            ["dataPort"] = _audio.DataPort, ["controlPort"] = _audio.ControlPort, ["type"] = 96
                        });
                    }
                }
                response["streams"] = outStreams;
            }
            return (200, BinaryPlist.Write(response));
        }

        public bool HasSession => _sessionStarted;

        private void EnsureSession(bool mirroring)
        {
            if (_sessionStarted) return;
            _endOthers = true;
            _sessionStarted = true;
            Sink.SessionStarted(_sessionId, _deviceName, mirroring);
        }

        private static string AudioFormatName(int ct) => ct switch
        {
            1 => "PCM", 2 => "ALAC", 4 => "AAC-LC", 8 => "AAC-ELD", _ => $"未知({ct})"
        };

        private void SetParameter(RtspRequest req)
        {
            var text = Encoding.ASCII.GetString(req.Body);
            if (text.StartsWith("volume:", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(text[7..].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var db))
                Sink.SetVolume(db);
        }

        private void Teardown(RtspRequest req)
        {
            var plist = req.Body.Length > 0 ? TryReadPlist(req.Body) : null;
            var types = (plist?.TryGetValue("streams", out var so) == true && so is List<object?> list)
                ? list.OfType<Dictionary<string, object?>>().Select(s => s.GetLong("type")).ToList()
                : [];

            if (types.Contains(96)) { _audio?.Dispose(); _audio = null; }
            if (types.Contains(110)) { _mirror?.Dispose(); _mirror = null; }
            if (types.Count == 0) EndSession();
        }

        private void EndSession()
        {
            _audio?.Dispose(); _audio = null;
            _mirror?.Dispose(); _mirror = null;
            _ntp?.Dispose(); _ntp = null;
            if (_sessionStarted)
            {
                _sessionStarted = false;
                Sink.SessionEnded(_sessionId);
                Log.Info($"AirPlay 会话结束：{_deviceName}");
            }
        }

        private static Dictionary<string, object?>? TryReadPlist(byte[] body)
        {
            try { return BinaryPlist.Read(body) as Dictionary<string, object?>; }
            catch { return null; }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true; // 之后的 SETUP 不会再创建接收器（Handle 在同一把锁里先检查 _disposed）
                EndSession();
            }
            client.Dispose();
        }
    }

    // ======================================================================
    // RTSP 请求解析
    // ======================================================================

    private sealed record RtspRequest(string Method, string Path, string Protocol, string? CSeq, Dictionary<string, string> Headers, byte[] Body);

    private sealed class BufferedReader(NetworkStream stream)
    {
        private readonly byte[] _buf = new byte[65536];
        private int _start, _end;

        public async Task<RtspRequest?> ReadRequest(CancellationToken ct)
        {
            // 读请求头
            int headerEnd;
            while ((headerEnd = _buf.AsSpan(_start, _end - _start).IndexOf("\r\n\r\n"u8)) < 0)
            {
                if (!await Fill(ct)) return null;
            }
            var head = Encoding.UTF8.GetString(_buf, _start, headerEnd);
            _start += headerEnd + 4;

            var lines = head.Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 3) throw new InvalidDataException("RTSP 请求行无效");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1))
            {
                int c = l.IndexOf(':');
                if (c > 0) headers[l[..c].Trim()] = l[(c + 1)..].Trim();
            }

            int len = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var n) ? n : 0;
            if (len < 0 || len > 4 * 1024 * 1024) throw new InvalidDataException("请求体过大");
            // 边收边存：不按对方声称的长度预先分配（否则大量只发请求头的连接就能占住大量内存）
            var bodyStream = new MemoryStream();
            while (bodyStream.Length < len)
            {
                if (_end == _start && !await Fill(ct)) return null;
                int take = (int)Math.Min(len - bodyStream.Length, _end - _start);
                bodyStream.Write(_buf, _start, take);
                _start += take;
            }
            var body = bodyStream.ToArray();

            var path = first[1];
            if (path.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                path = "/" + string.Join('/', path.Split('/').Skip(3));
            path = path.Split('?')[0];

            return new RtspRequest(first[0].ToUpperInvariant(), path, first[2].Trim(), headers.GetValueOrDefault("CSeq"), headers, body);
        }

        private async Task<bool> Fill(CancellationToken ct)
        {
            if (_start > 0)
            {
                Array.Copy(_buf, _start, _buf, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buf.Length) throw new InvalidDataException("请求头过大");
            int n = await stream.ReadAsync(_buf.AsMemory(_end), ct);
            if (n == 0) return false;
            _end += n;
            return true;
        }
    }
}
