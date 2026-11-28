using System.Security;
using System.Text;

namespace CastScreen.Dlna;

/// <summary>UPnP MediaRenderer 设备描述与三个服务（AVTransport / RenderingControl / ConnectionManager）的 SCPD。</summary>
public static class DlnaDescriptions
{
    public const string ServerHeader = "Windows/10.0 UPnP/1.0 CastScreen/1.0";
    public const string DeviceType = "urn:schemas-upnp-org:device:MediaRenderer:1";
    public const string AvTransport = "urn:schemas-upnp-org:service:AVTransport:1";
    public const string RenderingControl = "urn:schemas-upnp-org:service:RenderingControl:1";
    public const string ConnectionManager = "urn:schemas-upnp-org:service:ConnectionManager:1";

    public static readonly string[] ServiceTypes = [AvTransport, RenderingControl, ConnectionManager];

    /// <summary>可接收的媒体类型（交给 VLC，基本都能播）。</summary>
    public const string SinkProtocolInfo =
        "http-get:*:video/mp4:*,http-get:*:video/x-matroska:*,http-get:*:video/x-flv:*,http-get:*:video/mpeg:*," +
        "http-get:*:video/MP2T:*,http-get:*:video/quicktime:*,http-get:*:video/x-msvideo:*,http-get:*:video/x-ms-wmv:*," +
        "http-get:*:video/webm:*,http-get:*:application/vnd.apple.mpegurl:*,http-get:*:application/x-mpegURL:*," +
        "http-get:*:audio/mpeg:*,http-get:*:audio/mp4:*,http-get:*:audio/x-flac:*,http-get:*:audio/flac:*," +
        "http-get:*:audio/wav:*,http-get:*:audio/aac:*,http-get:*:audio/ogg:*," +
        "http-get:*:image/jpeg:*,http-get:*:image/png:*,http-get:*:image/gif:*," +
        "http-get:*:video/*:*,http-get:*:audio/*:*,http-get:*:image/*:*";

    public static string DeviceXml(string friendlyName, string uuid) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <root xmlns="urn:schemas-upnp-org:device-1-0" xmlns:dlna="urn:schemas-dlna-org:device-1-0">
          <specVersion><major>1</major><minor>0</minor></specVersion>
          <device>
            <deviceType>{DeviceType}</deviceType>
            <friendlyName>{SecurityElement.Escape(friendlyName)}</friendlyName>
            <manufacturer>CastScreen</manufacturer>
            <manufacturerURL>https://github.com/</manufacturerURL>
            <modelDescription>CastScreen Media Renderer</modelDescription>
            <modelName>CastScreen</modelName>
            <modelNumber>1.0</modelNumber>
            <serialNumber>{uuid}</serialNumber>
            <UDN>uuid:{uuid}</UDN>
            <dlna:X_DLNADOC>DMR-1.50</dlna:X_DLNADOC>
            <serviceList>
              <service>
                <serviceType>{AvTransport}</serviceType>
                <serviceId>urn:upnp-org:serviceId:AVTransport</serviceId>
                <SCPDURL>/AVTransport/scpd.xml</SCPDURL>
                <controlURL>/AVTransport/control</controlURL>
                <eventSubURL>/AVTransport/event</eventSubURL>
              </service>
              <service>
                <serviceType>{RenderingControl}</serviceType>
                <serviceId>urn:upnp-org:serviceId:RenderingControl</serviceId>
                <SCPDURL>/RenderingControl/scpd.xml</SCPDURL>
                <controlURL>/RenderingControl/control</controlURL>
                <eventSubURL>/RenderingControl/event</eventSubURL>
              </service>
              <service>
                <serviceType>{ConnectionManager}</serviceType>
                <serviceId>urn:upnp-org:serviceId:ConnectionManager</serviceId>
                <SCPDURL>/ConnectionManager/scpd.xml</SCPDURL>
                <controlURL>/ConnectionManager/control</controlURL>
                <eventSubURL>/ConnectionManager/event</eventSubURL>
              </service>
            </serviceList>
          </device>
        </root>
        """;

    // ---------- SCPD 定义 ----------
    // 参数： "名称:in|out:关联状态变量"
    // 状态变量： (名称, 类型, 是否事件, 允许值)

    private static readonly (string Name, string[] Args)[] AvtActions =
    [
        ("SetAVTransportURI", ["InstanceID:in:A_ARG_TYPE_InstanceID", "CurrentURI:in:AVTransportURI", "CurrentURIMetaData:in:AVTransportURIMetaData"]),
        ("SetNextAVTransportURI", ["InstanceID:in:A_ARG_TYPE_InstanceID", "NextURI:in:NextAVTransportURI", "NextURIMetaData:in:NextAVTransportURIMetaData"]),
        ("GetMediaInfo", ["InstanceID:in:A_ARG_TYPE_InstanceID", "NrTracks:out:NumberOfTracks", "MediaDuration:out:CurrentMediaDuration",
            "CurrentURI:out:AVTransportURI", "CurrentURIMetaData:out:AVTransportURIMetaData", "NextURI:out:NextAVTransportURI",
            "NextURIMetaData:out:NextAVTransportURIMetaData", "PlayMedium:out:PlaybackStorageMedium", "RecordMedium:out:RecordStorageMedium",
            "WriteStatus:out:RecordMediumWriteStatus"]),
        ("GetTransportInfo", ["InstanceID:in:A_ARG_TYPE_InstanceID", "CurrentTransportState:out:TransportState",
            "CurrentTransportStatus:out:TransportStatus", "CurrentSpeed:out:TransportPlaySpeed"]),
        ("GetPositionInfo", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Track:out:CurrentTrack", "TrackDuration:out:CurrentTrackDuration",
            "TrackMetaData:out:CurrentTrackMetaData", "TrackURI:out:CurrentTrackURI", "RelTime:out:RelativeTimePosition",
            "AbsTime:out:AbsoluteTimePosition", "RelCount:out:RelativeCounterPosition", "AbsCount:out:AbsoluteCounterPosition"]),
        ("GetDeviceCapabilities", ["InstanceID:in:A_ARG_TYPE_InstanceID", "PlayMedia:out:PossiblePlaybackStorageMedia",
            "RecMedia:out:PossibleRecordStorageMedia", "RecQualityModes:out:PossibleRecordQualityModes"]),
        ("GetTransportSettings", ["InstanceID:in:A_ARG_TYPE_InstanceID", "PlayMode:out:CurrentPlayMode", "RecQualityMode:out:CurrentRecordQualityMode"]),
        ("GetCurrentTransportActions", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Actions:out:CurrentTransportActions"]),
        ("Stop", ["InstanceID:in:A_ARG_TYPE_InstanceID"]),
        ("Play", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Speed:in:TransportPlaySpeed"]),
        ("Pause", ["InstanceID:in:A_ARG_TYPE_InstanceID"]),
        ("Seek", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Unit:in:A_ARG_TYPE_SeekMode", "Target:in:A_ARG_TYPE_SeekTarget"]),
        ("Next", ["InstanceID:in:A_ARG_TYPE_InstanceID"]),
        ("Previous", ["InstanceID:in:A_ARG_TYPE_InstanceID"]),
    ];

    private static readonly (string, string, bool, string[]?)[] AvtVars =
    [
        ("TransportState", "string", false, ["STOPPED", "PLAYING", "PAUSED_PLAYBACK", "TRANSITIONING", "NO_MEDIA_PRESENT"]),
        ("TransportStatus", "string", false, ["OK", "ERROR_OCCURRED"]),
        ("PlaybackStorageMedium", "string", false, ["NONE", "NETWORK"]),
        ("RecordStorageMedium", "string", false, ["NOT_IMPLEMENTED"]),
        ("PossiblePlaybackStorageMedia", "string", false, null),
        ("PossibleRecordStorageMedia", "string", false, null),
        ("CurrentPlayMode", "string", false, ["NORMAL"]),
        ("TransportPlaySpeed", "string", false, ["1"]),
        ("RecordMediumWriteStatus", "string", false, ["NOT_IMPLEMENTED"]),
        ("CurrentRecordQualityMode", "string", false, ["NOT_IMPLEMENTED"]),
        ("PossibleRecordQualityModes", "string", false, null),
        ("NumberOfTracks", "ui4", false, null),
        ("CurrentTrack", "ui4", false, null),
        ("CurrentTrackDuration", "string", false, null),
        ("CurrentMediaDuration", "string", false, null),
        ("CurrentTrackMetaData", "string", false, null),
        ("CurrentTrackURI", "string", false, null),
        ("AVTransportURI", "string", false, null),
        ("AVTransportURIMetaData", "string", false, null),
        ("NextAVTransportURI", "string", false, null),
        ("NextAVTransportURIMetaData", "string", false, null),
        ("RelativeTimePosition", "string", false, null),
        ("AbsoluteTimePosition", "string", false, null),
        ("RelativeCounterPosition", "i4", false, null),
        ("AbsoluteCounterPosition", "i4", false, null),
        ("CurrentTransportActions", "string", false, null),
        ("LastChange", "string", true, null),
        ("A_ARG_TYPE_SeekMode", "string", false, ["REL_TIME", "ABS_TIME", "ABS_COUNT", "REL_COUNT", "TRACK_NR"]),
        ("A_ARG_TYPE_SeekTarget", "string", false, null),
        ("A_ARG_TYPE_InstanceID", "ui4", false, null),
    ];

    private static readonly (string Name, string[] Args)[] RcsActions =
    [
        ("ListPresets", ["InstanceID:in:A_ARG_TYPE_InstanceID", "CurrentPresetNameList:out:PresetNameList"]),
        ("SelectPreset", ["InstanceID:in:A_ARG_TYPE_InstanceID", "PresetName:in:A_ARG_TYPE_PresetName"]),
        ("GetMute", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Channel:in:A_ARG_TYPE_Channel", "CurrentMute:out:Mute"]),
        ("SetMute", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Channel:in:A_ARG_TYPE_Channel", "DesiredMute:in:Mute"]),
        ("GetVolume", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Channel:in:A_ARG_TYPE_Channel", "CurrentVolume:out:Volume"]),
        ("SetVolume", ["InstanceID:in:A_ARG_TYPE_InstanceID", "Channel:in:A_ARG_TYPE_Channel", "DesiredVolume:in:Volume"]),
    ];

    private static readonly (string, string, bool, string[]?)[] RcsVars =
    [
        ("PresetNameList", "string", false, null),
        ("LastChange", "string", true, null),
        ("Mute", "boolean", false, null),
        ("Volume", "ui2", false, null),
        ("A_ARG_TYPE_Channel", "string", false, ["Master"]),
        ("A_ARG_TYPE_InstanceID", "ui4", false, null),
        ("A_ARG_TYPE_PresetName", "string", false, ["FactoryDefaults"]),
    ];

    private static readonly (string Name, string[] Args)[] CmActions =
    [
        ("GetProtocolInfo", ["Source:out:SourceProtocolInfo", "Sink:out:SinkProtocolInfo"]),
        ("GetCurrentConnectionIDs", ["ConnectionIDs:out:CurrentConnectionIDs"]),
        ("GetCurrentConnectionInfo", ["ConnectionID:in:A_ARG_TYPE_ConnectionID", "RcsID:out:A_ARG_TYPE_RcsID",
            "AVTransportID:out:A_ARG_TYPE_AVTransportID", "ProtocolInfo:out:A_ARG_TYPE_ProtocolInfo",
            "PeerConnectionManager:out:A_ARG_TYPE_ConnectionManager", "PeerConnectionID:out:A_ARG_TYPE_ConnectionID",
            "Direction:out:A_ARG_TYPE_Direction", "Status:out:A_ARG_TYPE_ConnectionStatus"]),
    ];

    private static readonly (string, string, bool, string[]?)[] CmVars =
    [
        ("SourceProtocolInfo", "string", true, null),
        ("SinkProtocolInfo", "string", true, null),
        ("CurrentConnectionIDs", "string", true, null),
        ("A_ARG_TYPE_ConnectionStatus", "string", false, ["OK", "ContentFormatMismatch", "InsufficientBandwidth", "UnreliableChannel", "Unknown"]),
        ("A_ARG_TYPE_ConnectionManager", "string", false, null),
        ("A_ARG_TYPE_Direction", "string", false, ["Input", "Output"]),
        ("A_ARG_TYPE_ProtocolInfo", "string", false, null),
        ("A_ARG_TYPE_ConnectionID", "i4", false, null),
        ("A_ARG_TYPE_AVTransportID", "i4", false, null),
        ("A_ARG_TYPE_RcsID", "i4", false, null),
    ];

    public static readonly string AvTransportScpd = BuildScpd(AvtActions, AvtVars, volumeRange: false);
    public static readonly string RenderingControlScpd = BuildScpd(RcsActions, RcsVars, volumeRange: true);
    public static readonly string ConnectionManagerScpd = BuildScpd(CmActions, CmVars, volumeRange: false);

    private static string BuildScpd((string Name, string[] Args)[] actions, (string, string, bool, string[]?)[] vars, bool volumeRange)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\">");
        sb.Append("<specVersion><major>1</major><minor>0</minor></specVersion><actionList>");
        foreach (var (name, args) in actions)
        {
            sb.Append($"<action><name>{name}</name><argumentList>");
            foreach (var a in args)
            {
                var p = a.Split(':');
                sb.Append($"<argument><name>{p[0]}</name><direction>{p[1]}</direction><relatedStateVariable>{p[2]}</relatedStateVariable></argument>");
            }
            sb.Append("</argumentList></action>");
        }
        sb.Append("</actionList><serviceStateTable>");
        foreach (var (name, type, events, allowed) in vars)
        {
            sb.Append($"<stateVariable sendEvents=\"{(events ? "yes" : "no")}\"><name>{name}</name><dataType>{type}</dataType>");
            if (allowed != null)
            {
                sb.Append("<allowedValueList>");
                foreach (var v in allowed) sb.Append($"<allowedValue>{v}</allowedValue>");
                sb.Append("</allowedValueList>");
            }
            if (volumeRange && name == "Volume")
                sb.Append("<allowedValueRange><minimum>0</minimum><maximum>100</maximum><step>1</step></allowedValueRange>");
            sb.Append("</stateVariable>");
        }
        sb.Append("</serviceStateTable></scpd>");
        return sb.ToString();
    }
}
