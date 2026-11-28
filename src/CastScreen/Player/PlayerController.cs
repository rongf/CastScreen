using System.Windows;
using CastScreen.Core;
using LibVLCSharp.Shared;

namespace CastScreen.Player;

public enum PlayerState
{
    NoMedia,
    Stopped,
    Transitioning,
    Playing,
    Paused
}

/// <summary>
/// 基于 LibVLC 的播放器。所有公开方法都是线程安全的，可在 DLNA 网络线程调用；
/// 窗口操作统一切到 UI 线程。
/// VLC 的播放 / 暂停 / 停止 / 释放都放进同一个后台队列按顺序执行：
/// 不在 UI 线程上同步调用（会卡死），不在 VLC 事件回调里直接调用（会死锁），也不会两个线程同时操作。
/// </summary>
public sealed class PlayerController : IPlayerAudio, IDisposable
{
    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _mp;
    private readonly object _gate = new();
    private PlayerWindow? _window;
    private AppSettings _settings;
    private Media? _media;
    private string? _uri;
    private string? _title;
    private PlayerState _state = PlayerState.NoMedia;
    private bool _userStopped;
    private int _playVersion;      // 每次播放 / 停止 / 换地址 +1：队列里过期的播放请求不再执行
    private Task _vlcQueue = Task.CompletedTask;
    private readonly object _queueLock = new();

    public event Action<PlayerState>? StateChanged;

    public PlayerController(AppSettings settings)
    {
        _settings = settings;
        _libVlc = VlcRuntime.Instance;
        _mp = new MediaPlayer(_libVlc)
        {
            EnableHardwareDecoding = true,
            EnableMouseInput = false,
            EnableKeyInput = false
        };

        _mp.Opening += (_, _) => SetState(PlayerState.Transitioning);
        _mp.Buffering += (_, e) => { if (e.Cache < 100 && _state != PlayerState.Paused) SetState(PlayerState.Transitioning); else if (_mp.IsPlaying) SetState(PlayerState.Playing); };
        _mp.Playing += (_, _) => SetState(PlayerState.Playing);
        _mp.Paused += (_, _) => SetState(PlayerState.Paused);
        _mp.Stopped += (_, _) => SetState(PlayerState.Stopped);
        _mp.EndReached += (_, _) =>
        {
            SetState(PlayerState.Stopped);
            int v = _playVersion;
            EnqueueVlc(() =>
            {
                if (v != _playVersion) return; // 已经开始播放别的
                _mp.Stop();
                CloseWindow(async: true);
            });
        };
        _mp.EncounteredError += (_, _) =>
        {
            Log.Error($"播放出错：{_uri}");
            SetState(PlayerState.Stopped);
            OnUi(w => w.ShowHint(CastScreen.Localization.Loc.T("Player.Failed")));
        };
        _mp.Vout += (_, e) => { if (e.Count > 0) OnUi(w => w.HideTitle()); };
    }

    public PlayerState State => _state;
    public string? CurrentUri => _uri;
    public string? CurrentTitle => _title;

    public TimeSpan Position => _mp.Time > 0 ? TimeSpan.FromMilliseconds(_mp.Time) : TimeSpan.Zero;

    public TimeSpan Duration
    {
        get
        {
            var len = _mp.Length;
            // _media 可能正被换掉 / 释放：读取和释放都在 _gate 里，避免访问已释放的 VLC 对象
            if (len <= 0) lock (_gate) if (_media != null) len = _media.Duration;
            return len > 0 ? TimeSpan.FromMilliseconds(len) : TimeSpan.Zero;
        }
    }

    public int Volume
    {
        get => Math.Clamp(_mp.Volume < 0 ? 100 : _mp.Volume, 0, 100);
        set => _mp.Volume = Math.Clamp(value, 0, 100);
    }

    public bool Mute
    {
        get => _mp.Mute;
        set => _mp.Mute = value;
    }

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
        OnUi(w => w.ApplySettings(settings));
    }

    /// <summary>设置要播放的地址（DLNA SetAVTransportURI），不立即播放。</summary>
    public void SetUri(string uri, string? title)
    {
        Media? old;
        lock (_gate)
        {
            _uri = uri;
            _title = title;
            old = _media;
            _media = null;
            _playVersion++;
        }
        // 不能在这里直接释放：VLC 队列里可能正把它交给播放器（直接释放会访问已释放的内存而崩溃）。
        // 放进队列，排在正在进行的操作后面再释放。
        if (old != null) EnqueueVlc(() => { lock (_gate) old.Dispose(); });
        Log.Info($"DLNA 投屏地址：{(title != null ? title + " " : "")}{uri}");
        if (_mp.IsPlaying || _state == PlayerState.Paused)
        {
            // 正在播放时切换节目：直接切到新地址
            Play();
        }
        else
        {
            SetState(PlayerState.Stopped);
        }
    }

    public void Play()
    {
        string? uri;
        bool resume;
        lock (_gate)
        {
            uri = _uri;
            resume = _state == PlayerState.Paused && _media != null;
        }
        if (uri == null) return;

        if (resume)
        {
            EnqueueVlc(() => _mp.SetPause(false));
            return;
        }
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
        {
            Log.Warn($"DLNA 投屏地址无效：{uri}");
            SetState(PlayerState.Stopped);
            return;
        }

        int version;
        lock (_gate) version = ++_playVersion;
        _userStopped = false;
        var window = ShowWindow();
        _ = window.Ready.ContinueWith(_ => EnqueueVlc(() =>
        {
            // 在队列里按顺序执行；等待期间又换了地址 / 点了停止，这次就不播了
            if (_userStopped || version != _playVersion) return;
            var media = new Media(_libVlc, parsed);
            media.AddOption(":network-caching=1500");
            // 部分视频网站的地址需要带 UA / Referer 才能访问
            media.AddOption(":http-user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) CastScreen/1.0");
            Media? old;
            lock (_gate)
            {
                old = _media;
                _media = media;
            }
            _mp.Play(media);
            lock (_gate) old?.Dispose();
        }), TaskScheduler.Default);
    }

    public void Pause() => EnqueueVlc(() => { if (_mp.CanPause) _mp.SetPause(true); });

    public void Stop()
    {
        _userStopped = true;
        lock (_gate) _playVersion++;
        EnqueueVlc(() => _mp.Stop());
        SetState(_uri == null ? PlayerState.NoMedia : PlayerState.Stopped);
        CloseWindow();
    }

    public void Seek(TimeSpan target) => EnqueueVlc(() => { if (_mp.IsSeekable) _mp.Time = (long)target.TotalMilliseconds; });

    private Task EnqueueVlc(Action action)
    {
        lock (_queueLock)
            return _vlcQueue = _vlcQueue.ContinueWith(_ =>
            {
                try { action(); }
                catch (Exception ex) { Log.Warn($"DLNA 播放器操作失败：{ex.Message}"); }
            }, TaskScheduler.Default);
    }

    private PlayerWindow ShowWindow()
    {
        return Application.Current.Dispatcher.Invoke(() =>
        {
            if (_window == null)
            {
                var w = new PlayerWindow(_mp) { Audio = this, CropSource = "dlna" };
                w.UserClosed += () =>
                {
                    Log.Info("用户关闭了播放窗口");
                    if (_window == w) _window = null;
                    Stop();
                };
                _window = w;
            }
            _window.SetTitle(_title);
            if (!_window.IsVisible) _window.ShowOn(_settings, Application.Current.MainWindow);
            else _window.Activate();
            return _window;
        });
    }

    /// <summary>
    /// 关闭播放窗口。默认同步：保证旧窗口先关掉（并与 VLC 解绑），再创建下一个播放窗口。
    /// 在 VLC 队列里调用时用异步，避免队列等 UI 线程。
    /// </summary>
    private void CloseWindow(bool async = false)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        void Close()
        {
            var w = _window;
            _window = null;
            w?.CloseByCode();
        }
        if (async) dispatcher.BeginInvoke(Close);
        else dispatcher.Invoke(Close);
    }

    private void OnUi(Action<PlayerWindow> action)
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(() => { if (_window != null) action(_window); });
    }

    private void SetState(PlayerState s)
    {
        if (_state == s) return;
        _state = s;
        StateChanged?.Invoke(s);
    }

    /// <summary>
    /// 退出程序时释放。先关窗口（与 VLC 解绑），停止和释放放进 VLC 队列，排在之前的操作后面
    /// （不在 UI 线程上直接停止 / 释放，也不会和队列里的停止同时操作同一个播放器）。最多等 3 秒。
    /// </summary>
    public void Dispose()
    {
        _userStopped = true;
        lock (_gate) _playVersion++;
        CloseWindow();
        EnqueueVlc(() =>
        {
            _mp.Stop();
            _mp.Dispose();
            lock (_gate)
            {
                _media?.Dispose();
                _media = null;
            }
        }).Wait(TimeSpan.FromSeconds(3));
    }
}
