using CastScreen.Core;
using LibVLCSharp.Shared;

namespace CastScreen.Player;

/// <summary>
/// 全局共享的 LibVLC 实例（初始化要扫描插件，比较慢，成功后只做一次）。
/// 初始化失败不会被记住：下次访问会重试（Lazy 会缓存异常，导致必须重启程序）。
/// </summary>
public static class VlcRuntime
{
    private static readonly object Gate = new();
    private static LibVLC? _instance;

    public static LibVLC Instance
    {
        get
        {
            lock (Gate) return _instance ??= Create();
        }
    }

    private static LibVLC Create()
    {
        LibVLCSharp.Shared.Core.Initialize();
        var vlc = new LibVLC("--no-video-title-show", "--http-reconnect");
        vlc.Log += (_, e) =>
        {
            if (e.Level >= LogLevel.Error) Log.Warn($"[VLC {e.Module}] {e.Message}");
        };
        return vlc;
    }
}
