using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Xml.Linq;
using CastScreen.Core;
using CastScreen.Player;

namespace CastScreen.Dlna;

/// <summary>DLNA 数字媒体渲染器（DMR）：手机 App 把视频 / 音乐 / 图片地址推过来，由本机播放。</summary>
public sealed class DlnaRenderer : IDisposable
{
    private readonly PlayerController _player;
    private readonly string _friendlyName;
    private readonly string _uuid;
    private readonly int _preferredPort;
    private readonly MiniHttpServer _http;
    private readonly SsdpServer _ssdp;
    private readonly HttpClient _eventClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly ConcurrentDictionary<string, Subscription> _subs = new();
    private string _metadata = "";

    private sealed class Subscription
    {
        public required string Sid { get; init; }
        public required string Service { get; init; }
        public required List<string> Callbacks { get; init; }
        public DateTime Expires { get; set; }
        public required IPAddress Owner { get; init; }
        public uint Seq;
    }

    private const int MaxSubscriptions = 64;          // 总数上限
    private const int MaxSubscriptionsPerHost = 8;    // 每个设备上限（超出时替换它最旧的订阅）

    public int Port => _http.Port;

    public DlnaRenderer(PlayerController player, string friendlyName, string uuid, int port)
    {
        _player = player;
        _friendlyName = friendlyName;
        _uuid = uuid;
        _preferredPort = port;
        _http = new MiniHttpServer(Handle);
        _ssdp = new SsdpServer(uuid, () => _http.Port);
        _player.StateChanged += OnPlayerStateChanged;
    }

    public void Start()
    {
        _http.Start(_preferredPort);
        _ssdp.Start();
        var ips = string.Join(", ", SsdpServer.LocalAddresses().Select(a => a.Ip));
        Log.Info($"DLNA 已启动：\"{_friendlyName}\" 端口 {_http.Port}（{ips}）");
    }

    // ================= HTTP 路由 =================

    private async Task<HttpResponse> Handle(HttpRequest req)
    {
        var path = req.Path.Split('?')[0];
        switch (req.Method, path)
        {
            case ("GET" or "HEAD", "/description.xml"):
                return HttpResponse.Xml(DlnaDescriptions.DeviceXml(_friendlyName, _uuid));
            case ("GET" or "HEAD", "/AVTransport/scpd.xml"):
                return HttpResponse.Xml(DlnaDescriptions.AvTransportScpd);
            case ("GET" or "HEAD", "/RenderingControl/scpd.xml"):
                return HttpResponse.Xml(DlnaDescriptions.RenderingControlScpd);
            case ("GET" or "HEAD", "/ConnectionManager/scpd.xml"):
                return HttpResponse.Xml(DlnaDescriptions.ConnectionManagerScpd);
            case ("POST", "/AVTransport/control"):
                return Soap(req, DlnaDescriptions.AvTransport, AvTransportAction);
            case ("POST", "/RenderingControl/control"):
                return Soap(req, DlnaDescriptions.RenderingControl, RenderingControlAction);
            case ("POST", "/ConnectionManager/control"):
                return Soap(req, DlnaDescriptions.ConnectionManager, ConnectionManagerAction);
            case ("SUBSCRIBE", _) when path.EndsWith("/event"):
                return Subscribe(req, path.Split('/')[1]);
            case ("UNSUBSCRIBE", _) when path.EndsWith("/event"):
                if (req.Header("SID") is { } sid) _subs.TryRemove(sid, out _);
                return HttpResponse.Empty(200, "OK");
        }
        await Task.CompletedTask;
        return HttpResponse.Empty(404, "Not Found");
    }

    // ================= SOAP =================

    private sealed class SoapError(int code, string description) : Exception(description)
    {
        public int Code { get; } = code;
    }

    private static HttpResponse Soap(HttpRequest req, string serviceType,
        Func<string, Dictionary<string, string>, IEnumerable<(string, string)>> action)
    {
        string name;
        Dictionary<string, string> args;
        try
        {
            var doc = XDocument.Parse(req.BodyText);
            var body = doc.Root!.Elements().First(e => e.Name.LocalName == "Body");
            var actionEl = body.Elements().First();
            name = actionEl.Name.LocalName;
            args = actionEl.Elements().ToDictionary(e => e.Name.LocalName, e => e.Value);
        }
        catch (Exception ex)
        {
            Log.Warn($"无法解析 SOAP 请求：{ex.Message}");
            return SoapFault(401, "Invalid Action");
        }

        try
        {
            var outArgs = action(name, args);
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
            sb.Append($"<u:{name}Response xmlns:u=\"{serviceType}\">");
            foreach (var (k, v) in outArgs) sb.Append($"<{k}>{SecurityElement.Escape(v)}</{k}>");
            sb.Append($"</u:{name}Response></s:Body></s:Envelope>");
            var resp = HttpResponse.Xml(sb.ToString());
            resp.Headers["EXT"] = "";
            return resp;
        }
        catch (SoapError e)
        {
            Log.Warn($"DLNA {name} 失败：{e.Message}");
            return SoapFault(e.Code, e.Message);
        }
    }

    private static HttpResponse SoapFault(int code, string description) => HttpResponse.Xml(
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>" +
        "<s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail>" +
        $"<UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>{code}</errorCode><errorDescription>{SecurityElement.Escape(description)}</errorDescription></UPnPError>" +
        "</detail></s:Fault></s:Body></s:Envelope>", 500);

    private static readonly (string, string)[] None = [];

    private static readonly string[] AllowedSchemes = ["http", "https", "rtsp", "rtmp", "mms"];

    /// <summary>投屏地址必须是绝对的网络地址（http / https / rtsp / rtmp / mms）。</summary>
    public static bool IsAllowedMediaUri(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u)
        && AllowedSchemes.Contains(u.Scheme, StringComparer.OrdinalIgnoreCase)
        && !u.IsUnc && !string.IsNullOrEmpty(u.Host);

    private IEnumerable<(string, string)> AvTransportAction(string name, Dictionary<string, string> a)
    {
        switch (name)
        {
            case "SetAVTransportURI":
            {
                var uri = a.GetValueOrDefault("CurrentURI", "").Trim();
                if (string.IsNullOrEmpty(uri)) throw new SoapError(714, "Illegal MIME-type");
                // 只接受网络地址：不允许 file://、\共享路径、smb:// 等（局域网里任何设备都能发这个命令）
                if (!IsAllowedMediaUri(uri)) throw new SoapError(716, "Resource not found");
                _metadata = a.GetValueOrDefault("CurrentURIMetaData", "");
                _player.SetUri(uri, TitleFromMetadata(_metadata));
                return None;
            }
            case "SetNextAVTransportURI":
                return None;
            case "Play":
                _player.Play();
                return None;
            case "Pause":
                _player.Pause();
                return None;
            case "Stop":
                _player.Stop();
                return None;
            case "Seek":
            {
                var unit = a.GetValueOrDefault("Unit", "REL_TIME");
                var target = a.GetValueOrDefault("Target", "");
                if (unit is "REL_TIME" or "ABS_TIME" && TryParseTime(target, out var t)) _player.Seek(t);
                else throw new SoapError(710, "Seek mode not supported");
                return None;
            }
            case "Next":
            case "Previous":
                return None;
            case "GetTransportInfo":
                return [("CurrentTransportState", TransportState), ("CurrentTransportStatus", "OK"), ("CurrentSpeed", "1")];
            case "GetPositionInfo":
            {
                var dur = FormatTime(_player.Duration);
                var pos = FormatTime(_player.Position);
                return
                [
                    ("Track", _player.CurrentUri == null ? "0" : "1"), ("TrackDuration", dur), ("TrackMetaData", _metadata),
                    ("TrackURI", _player.CurrentUri ?? ""), ("RelTime", pos), ("AbsTime", pos),
                    ("RelCount", "2147483647"), ("AbsCount", "2147483647")
                ];
            }
            case "GetMediaInfo":
                return
                [
                    ("NrTracks", _player.CurrentUri == null ? "0" : "1"), ("MediaDuration", FormatTime(_player.Duration)),
                    ("CurrentURI", _player.CurrentUri ?? ""), ("CurrentURIMetaData", _metadata),
                    ("NextURI", ""), ("NextURIMetaData", ""), ("PlayMedium", "NETWORK"),
                    ("RecordMedium", "NOT_IMPLEMENTED"), ("WriteStatus", "NOT_IMPLEMENTED")
                ];
            case "GetDeviceCapabilities":
                return [("PlayMedia", "NETWORK"), ("RecMedia", "NOT_IMPLEMENTED"), ("RecQualityModes", "NOT_IMPLEMENTED")];
            case "GetTransportSettings":
                return [("PlayMode", "NORMAL"), ("RecQualityMode", "NOT_IMPLEMENTED")];
            case "GetCurrentTransportActions":
                return [("Actions", _player.State == PlayerState.Playing ? "Pause,Stop,Seek" : "Play,Stop,Seek")];
            default:
                throw new SoapError(401, "Invalid Action");
        }
    }

    private IEnumerable<(string, string)> RenderingControlAction(string name, Dictionary<string, string> a)
    {
        switch (name)
        {
            case "GetVolume":
                return [("CurrentVolume", _player.Volume.ToString())];
            case "SetVolume":
                if (int.TryParse(a.GetValueOrDefault("DesiredVolume"), out var v)) _player.Volume = v;
                NotifyRendering();
                return None;
            case "GetMute":
                return [("CurrentMute", _player.Mute ? "1" : "0")];
            case "SetMute":
                var m = a.GetValueOrDefault("DesiredMute", "0");
                _player.Mute = m is "1" or "true" or "True";
                NotifyRendering();
                return None;
            case "ListPresets":
                return [("CurrentPresetNameList", "FactoryDefaults")];
            case "SelectPreset":
                return None;
            default:
                throw new SoapError(401, "Invalid Action");
        }
    }

    private static IEnumerable<(string, string)> ConnectionManagerAction(string name, Dictionary<string, string> a) => name switch
    {
        "GetProtocolInfo" => [("Source", ""), ("Sink", DlnaDescriptions.SinkProtocolInfo)],
        "GetCurrentConnectionIDs" => [("ConnectionIDs", "0")],
        "GetCurrentConnectionInfo" =>
        [
            ("RcsID", "0"), ("AVTransportID", "0"), ("ProtocolInfo", ""), ("PeerConnectionManager", ""),
            ("PeerConnectionID", "-1"), ("Direction", "Input"), ("Status", "OK")
        ],
        _ => throw new SoapError(401, "Invalid Action")
    };

    private string TransportState => _player.State switch
    {
        PlayerState.Playing => "PLAYING",
        PlayerState.Paused => "PAUSED_PLAYBACK",
        PlayerState.Transitioning => "TRANSITIONING",
        PlayerState.Stopped => "STOPPED",
        _ => "NO_MEDIA_PRESENT"
    };

    // ================= GENA 事件 =================

    private HttpResponse Subscribe(HttpRequest req, string service)
    {
        var timeout = 1800;
        if (req.Header("TIMEOUT") is { } t && t.StartsWith("Second-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(t[7..], out var sec)) timeout = Math.Clamp(sec, 60, 7200);

        string sid;
        if (req.Header("SID") is { } existing && _subs.TryGetValue(existing, out var sub))
        {
            sid = existing; // 续订
            sub.Expires = DateTime.UtcNow.AddSeconds(timeout);
        }
        else
        {
            // 回调地址必须指向订阅者自己：否则局域网里任何设备都能让这台电脑向别的机器发请求
            var owner = Normalize(req.Remote.Address);
            var callbacks = (req.Header("CALLBACK") ?? "")
                .Split('>', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim().TrimStart('<'))
                .Where(s => Uri.TryCreate(s, UriKind.Absolute, out var u)
                            && u.Scheme == Uri.UriSchemeHttp
                            && IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip)
                            && Normalize(ip).Equals(owner))
                .Take(3)
                .ToList();
            if (callbacks.Count == 0) return HttpResponse.Empty(412, "Precondition Failed");

            PruneExpired();
            var mine = _subs.Values.Where(x => x.Owner.Equals(owner)).OrderBy(x => x.Expires).ToList();
            for (int i = 0; i <= mine.Count - MaxSubscriptionsPerHost; i++) _subs.TryRemove(mine[i].Sid, out _); // 同一设备重复订阅：替换最旧的
            if (_subs.Count >= MaxSubscriptions) return HttpResponse.Empty(503, "Service Unavailable");

            sid = "uuid:" + Guid.NewGuid();
            sub = new Subscription { Sid = sid, Service = service, Callbacks = callbacks, Expires = DateTime.UtcNow.AddSeconds(timeout), Owner = owner };
            _subs[sid] = sub;
            // 订阅成功后需要发送初始事件
            _ = Task.Delay(200).ContinueWith(_ => SendEvent(sub, InitialEvent(service)));
        }

        var resp = HttpResponse.Empty(200, "OK");
        resp.Headers["SID"] = sid;
        resp.Headers["TIMEOUT"] = $"Second-{timeout}";
        return resp;
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private void PruneExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var x in _subs.Values.Where(x => x.Expires < now).ToList()) _subs.TryRemove(x.Sid, out _);
    }

    private string InitialEvent(string service) => service switch
    {
        "AVTransport" => AvtLastChange(),
        "RenderingControl" => RcsLastChange(),
        _ => PropertySet(("SourceProtocolInfo", ""), ("SinkProtocolInfo", DlnaDescriptions.SinkProtocolInfo), ("CurrentConnectionIDs", "0"))
    };

    private string AvtLastChange()
    {
        var inner =
            "<Event xmlns=\"urn:schemas-upnp-org:metadata-1-0/AVT/\"><InstanceID val=\"0\">" +
            $"<TransportState val=\"{TransportState}\"/>" +
            "<TransportStatus val=\"OK\"/>" +
            $"<AVTransportURI val=\"{SecurityElement.Escape(_player.CurrentUri ?? "")}\"/>" +
            $"<CurrentTrackDuration val=\"{FormatTime(_player.Duration)}\"/>" +
            $"<CurrentTransportActions val=\"{(_player.State == PlayerState.Playing ? "Pause,Stop,Seek" : "Play,Stop,Seek")}\"/>" +
            "</InstanceID></Event>";
        return PropertySet(("LastChange", inner));
    }

    private string RcsLastChange()
    {
        var inner =
            "<Event xmlns=\"urn:schemas-upnp-org:metadata-1-0/RCS/\"><InstanceID val=\"0\">" +
            $"<Volume channel=\"Master\" val=\"{_player.Volume}\"/>" +
            $"<Mute channel=\"Master\" val=\"{(_player.Mute ? 1 : 0)}\"/>" +
            "</InstanceID></Event>";
        return PropertySet(("LastChange", inner));
    }

    private static string PropertySet(params (string Name, string Value)[] props)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?><e:propertyset xmlns:e=\"urn:schemas-upnp-org:event-1-0\">");
        foreach (var (n, v) in props) sb.Append($"<e:property><{n}>{SecurityElement.Escape(v)}</{n}></e:property>");
        sb.Append("</e:propertyset>");
        return sb.ToString();
    }

    private void OnPlayerStateChanged(PlayerState state)
    {
        var body = AvtLastChange();
        foreach (var sub in _subs.Values.Where(s => s.Service == "AVTransport")) _ = SendEvent(sub, body);
    }

    private void NotifyRendering()
    {
        var body = RcsLastChange();
        foreach (var sub in _subs.Values.Where(s => s.Service == "RenderingControl")) _ = SendEvent(sub, body);
    }

    private async Task SendEvent(Subscription sub, string body)
    {
        if (sub.Expires < DateTime.UtcNow)
        {
            _subs.TryRemove(sub.Sid, out _);
            return;
        }
        var seq = Interlocked.Increment(ref sub.Seq) - 1;
        foreach (var cb in sub.Callbacks)
        {
            try
            {
                using var msg = new HttpRequestMessage(new HttpMethod("NOTIFY"), cb)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/xml")
                };
                msg.Headers.TryAddWithoutValidation("NT", "upnp:event");
                msg.Headers.TryAddWithoutValidation("NTS", "upnp:propchange");
                msg.Headers.TryAddWithoutValidation("SID", sub.Sid);
                msg.Headers.TryAddWithoutValidation("SEQ", seq.ToString());
                using var _ = await _eventClient.SendAsync(msg);
                return;
            }
            catch
            {
                // 回调地址不可达，换下一个
            }
        }
    }

    // ================= 工具 =================

    private static string? TitleFromMetadata(string didl)
    {
        if (string.IsNullOrWhiteSpace(didl)) return null;
        try
        {
            var doc = XDocument.Parse(didl);
            return doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value;
        }
        catch
        {
            return null;
        }
    }

    public static string FormatTime(TimeSpan t) =>
        $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";

    public static bool TryParseTime(string text, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        var parts = text.Trim().Split(':');
        if (parts.Length is < 1 or > 3) return false;
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return false;
            total = total * 60 + v;
        }
        result = TimeSpan.FromSeconds(total);
        return true;
    }

    public void Dispose()
    {
        _player.StateChanged -= OnPlayerStateChanged;
        _ssdp.Dispose();
        _http.Dispose();
        _eventClient.Dispose();
    }
}
