using System.Windows;
using CastScreen.Core;

namespace CastScreen.AirPlay.Native;

/// <summary>AirPlay 接收：组合协议服务端和播放端。</summary>
public sealed class AirPlayService : IDisposable
{
    private AirPlayServer? _server;
    private AirPlayPlayer? _player;

    public bool IsRunning => _server != null;

    /// <summary>
    /// 把分辨率设置换算成像素："auto" = 播放屏幕的分辨率，其它为 "宽x高"。
    /// 这是告诉 iPhone / iPad 的“电视”尺寸，对方按自己的屏幕比例在这个范围内发送画面。
    /// </summary>
    public static (int W, int H) ResolveResolution(string value, string? playerScreen, Window? reference)
    {
        if (value == "auto")
        {
            try
            {
                var m = Monitors.Resolve(playerScreen, reference);
                return (m.Bounds.Width, m.Bounds.Height);
            }
            catch
            {
                return (1920, 1080);
            }
        }
        var parts = value.Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) && w >= 320 && h >= 240)
            return (w, h);
        return (1920, 1080);
    }

    public bool Start(AppSettings s)
    {
        Stop();
        try
        {
            var (w, h) = ResolveResolution(s.AirPlayResolution, s.PlayerScreen, Application.Current?.MainWindow);
            Log.Info($"AirPlay 分辨率：{w}×{h}（{s.AirPlayFps} fps）");

            _player = new AirPlayPlayer(s);
            var config = new AirPlayConfig(s.DeviceName, s.AirPlayDeviceId, Convert.FromBase64String(s.AirPlayKeySeed), w, h, s.AirPlayFps);
            var server = _server = new AirPlayServer(config, _player);
            _player.UserClosed += () => server.DisconnectAll();
            _server.Start();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"AirPlay 启动失败：{ex}");
            Stop();
            return false;
        }
    }

    public void UpdateSettings(AppSettings s) => _player?.UpdateSettings(s);

    public void Stop()
    {
        _server?.Dispose();
        _server = null;
        _player?.Dispose();
        _player = null;
    }

    public void Dispose() => Stop();
}
