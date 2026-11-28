namespace CastScreen.Player;

/// <summary>播放窗口控制条使用的音量接口（DLNA 和 AirPlay 的播放器各自实现）。</summary>
public interface IPlayerAudio
{
    /// <summary>0 ~ 100。</summary>
    int Volume { get; set; }
    bool Mute { get; set; }
}
