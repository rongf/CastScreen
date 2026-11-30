using System.Windows;
using CastScreen.Core;
using CastScreen.Player;
using LibVLCSharp.Shared;

namespace CastScreen.AirPlay.Native;

/// <summary>
/// AirPlay 画面 / 声音的播放端（都交给 VLC）：
///   视频：H.264 → 实时 MPEG-TS（带明确 PTS/DTS，延迟低）→ 视频播放器（显示在播放窗口里）；
///   音频：AAC-ELD / AAC / ALAC → 实时 MKV（可携带 ELD 的解码配置）→ 音频播放器。
/// 两路时间戳都来自发送端的 NTP 时钟。窗口模式 / 全屏与 DLNA 一致（双击 / F11 / Esc）。
/// </summary>
public sealed class AirPlayPlayer : IAirPlaySink, IPlayerAudio, IDisposable
{
    private readonly object _gate = new();
    private AppSettings _settings;
    private MediaPlayer? _videoPlayer;
    private MediaPlayer? _audioPlayer;
    private PlayerWindow? _window;

    private LiveMediaInput? _videoInput;
    private TsLiveWriter? _videoWriter;
    private LiveMediaInput? _audioInput;
    private MkvLiveWriter? _audioWriter;
    private readonly List<IDisposable> _media = [];

    private string? _sessionId;
    private string _deviceName = "";
    private bool _mirroring;
    private int _audioCt = 8;
    private byte[]? _sps, _pps;
    private bool _paramsChanged;
    private int _srcW, _srcH;     // 发送端报告的画面尺寸（旋转时立即变化；VLC 自己报告的尺寸会滞后几分钟）
    private bool _disposed;

    // 本机时间轴（视频和声音共用，保证二者对齐）。
    // 视频时间戳用本机收到画面的时间，而不是 iPad 的时钟：
    // 两个时钟的快慢不同，屏幕静止时 iPad 也会停发；用 iPad 的时间戳，VLC 会认为数据“来晚了”，
    // 调整缓冲后可能一直卡在等待里（画面冻结、声音照常）。用本机时间，时间戳永远和 VLC 的时钟一致。
    private readonly System.Diagnostics.Stopwatch _videoClock = new();
    // 最近一个关键帧以来的所有帧：重启视频播放时先喂给新播放器，画面立即恢复，不用等 iPad 的下一个关键帧（可能很久）
    private readonly List<(byte[] Nals, bool Key)> _gop = [];
    private long _gopBytes;
    private bool _gopValid;
    private const int GopMaxFrames = 3600;
    private const long GopMaxBytes = 64L * 1024 * 1024;
    // 看门狗：一直有画面到达、但 VLC 3 秒没有显示新画面时，重启视频播放
    private Timer? _watchdog;
    private Media? _videoMedia;
    private long _framesWritten;
    private long _lastShown = -1, _framesAtProgress;
    private DateTime _lastProgress;
    private bool _restartSkippedLogged;
    private int _volume = 100;
    private int _generation; // 每次停止 / 新会话 +1，用于丢弃过期的 UI 回调
    private Task _vlcQueue = Task.CompletedTask; // VLC 的播放 / 停止按顺序执行（不能在 UI 线程上调用，会死锁）
    private readonly object _queueLock = new();

    /// <summary>用户关闭了播放窗口：服务端应断开发送端。</summary>
    public event Action? UserClosed;

    public AirPlayPlayer(AppSettings settings) => _settings = settings;

    public void UpdateSettings(AppSettings s)
    {
        _settings = s;
        Application.Current?.Dispatcher.BeginInvoke(() => _window?.ApplySettings(s));
    }

    /// <summary>有进行中的会话且未释放（调用方需持有 _gate）。</summary>
    private bool Active => !_disposed && _sessionId != null;

    // ================= IAirPlaySink =================

    public void SessionStarted(string sessionId, string deviceName, bool mirroring)
    {
        lock (_gate)
        {
            StopAll();
            _sessionId = sessionId;
            _deviceName = deviceName;
            _mirroring = mirroring;
            _audioCt = 8;
            ResetAudioSync();
            _sps = _pps = null;
            _srcW = _srcH = 0;
        }
        Log.Info($"AirPlay 开始投屏：{deviceName}{(mirroring ? "（屏幕镜像）" : "（音频）")}");
    }

    public void AudioFormat(int compressionType, int samplesPerFrame)
    {
        lock (_gate) _audioCt = compressionType;
    }

    public void VideoCodec(byte[] avcC, byte[] sps, byte[] pps, int width, int height)
    {
        lock (_gate)
        {
            if (!Active) return; // 会话已结束 / 已释放：迟到的数据不能再打开窗口
            _mirroring = true;
            if (_sps != null && !_sps.AsSpan().SequenceEqual(sps)) _paramsChanged = true; // 旋转 / 分辨率变化
            _sps = sps;
            _pps = pps;
            if (width > 0 && height > 0 && (width != _srcW || height != _srcH))
            {
                _srcW = width;
                _srcH = height;
                Application.Current?.Dispatcher.BeginInvoke(() => _window?.SetSourceSize(width, height));
            }
            if (_videoWriter == null) StartVideo();
        }
    }

    public void VideoFrame(byte[] avccNals, long micros, bool keyframe)
    {
        lock (_gate)
        {
            if (!Active) return;
            if (_videoWriter == null) return;
            bool key = keyframe || _paramsChanged; // 带上 SPS / PPS
            // 只有真正的关键帧（IDR）才能作为补发的起点：从普通帧开始补发，新播放器解不出画面
            if (keyframe)
            {
                _gop.Clear();
                _gopBytes = 0;
                _gopValid = true;
            }
            if (_gopValid)
            {
                _gop.Add((avccNals, key));
                _gopBytes += avccNals.Length;
                if (_gop.Count > GopMaxFrames || _gopBytes > GopMaxBytes)
                {
                    // 关键帧间隔太长：不再缓存（重启时只能等下一个关键帧）
                    _gop.Clear();
                    _gopBytes = 0;
                    _gopValid = false;
                }
            }
            _videoWriter.WriteVideo(avccNals, VideoMs(), key, _sps, _pps);
            _paramsChanged = false;
            _framesWritten++;
        }
    }

    public void AudioFrame(byte[] frame, long micros)
    {
        lock (_gate)
        {
            if (!Active) return;
            if (_mirroring && _videoWriter == null) return; // 镜像：等画面开始后再出声
            if (_audioCt == -1) return; // 不支持的音频格式：已警告过，丢弃
            if (_audioWriter == null && !StartAudio()) return;
            long ms = AudioMs(micros);
            if (ms < 0) return; // 丢弃（来晚了，或者为了追上进度）
            _audioWriter!.WriteBlock(MkvLiveWriter.AudioTrack, ms, true, frame);
        }
    }

    public void SetVolume(double db)
    {
        // AirPlay 音量：-30 ~ 0 dB，-144 为静音
        int vol = db <= -30 ? 0 : (int)Math.Round((db + 30) / 30 * 100);
        lock (_gate)
        {
            _volume = Math.Clamp(vol, 0, 100);
            if (_audioPlayer != null) _audioPlayer.Volume = _volume;
        }
    }

    // ================= IPlayerAudio（播放窗口控制条） =================

    private bool _mute;

    int IPlayerAudio.Volume
    {
        get => _volume;
        set
        {
            lock (_gate)
            {
                _volume = Math.Clamp(value, 0, 100);
                if (_audioPlayer != null) _audioPlayer.Volume = _volume;
            }
        }
    }

    bool IPlayerAudio.Mute
    {
        get => _mute;
        set
        {
            lock (_gate)
            {
                _mute = value;
                if (_audioPlayer != null) _audioPlayer.Mute = value;
            }
        }
    }

    public void MirrorStreamClosed() { }

    public void SessionEnded(string sessionId)
    {
        lock (_gate)
        {
            if (sessionId != _sessionId) return;
            StopAll();
            _sessionId = null;
        }
    }

    // ================= 播放 =================


    private static MkvLiveWriter.AudioInfo? AudioInfoFor(int ct) => ct switch
    {
        // AAC-ELD 44100Hz 立体声，每帧 480 样本
        8 => new("A_AAC", [0xF8, 0xE8, 0x50, 0x00], 44100, 2),
        // AAC-LC 44100Hz 立体声
        4 => new("A_AAC", [0x12, 0x10], 44100, 2),
        // ALAC：ALACSpecificConfig（每帧 352 样本，16 位，立体声，44100Hz）
        2 => new("A_ALAC", [0x00, 0x00, 0x01, 0x60, 0x00, 0x10, 0x28, 0x0a, 0x0e, 0x02, 0x00, 0xff,
                            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xac, 0x44], 44100, 2),
        _ => null
    };

    private void StartVideo()
    {
        var input = new LiveMediaInput(seekable: false);
        _videoInput = input;
        _videoWriter = new TsLiveWriter(input.Writer);
        int gen = _generation;
        ShowWindowAndPlay(gen, input, video: true);
        _lastShown = -1;
        _lastProgress = DateTime.UtcNow;
        _framesAtProgress = _framesWritten;
        _watchdog ??= new Timer(_ => EnqueueVlc(CheckVideo), null, 1000, 1000);
    }

    /// <summary>视频时间戳（毫秒）：本机收到画面的时间，从第一帧前 200ms 开始。调用方需持有 _gate。</summary>
    private long VideoMs() => ClockMs() + TargetLeadMs;

    /// <summary>本机时间轴（毫秒，从第一个画面 / 声音到达开始）。调用方需持有 _gate。</summary>
    private long ClockMs()
    {
        if (!_videoClock.IsRunning) _videoClock.Start();
        return _videoClock.ElapsedMilliseconds;
    }

    // ---- 声音同步 ----
    // 声音的时间戳沿用 iPad 的采样时间（保证连续、不出杂音），但用一个偏移量对齐到本机时间轴，
    // 目标是和视频一样“到达后约 200ms 播放”。两种情况会让声音越来越落后于画面，都在这里纠正：
    //  1. Wi-Fi 卡顿后声音包成批迟到：VLC 会加大缓冲并且不再减小（日志 “pts_delay increased”）。
    //     这里把赶不上播放的包直接丢掉，缓冲就不会被加大。
    //  2. iPad 和电脑的时钟快慢不同：领先越来越多就丢几个包追上；持续落后就重新对齐一次。
    private const long TargetLeadMs = 200, MinLeadMs = 60, MaxLeadMs = 450;

    // VLC 读到“来晚了”的时间戳时（电脑忙、Wi-Fi 卡顿等），默认会清空解码器并加大缓冲。
    // 清空后 H.264 解码器要等下一个关键帧才出画面，而 iPad 镜像很久才发一个关键帧：画面冻结 / 白屏。
    // clock-jitter 设为负数时，VLC 改为只重新对齐时钟，不清空解码器（见 VLC 3 es_out.c 的 ES_OUT_SET_GROUP_PCR）。
    private const string NoFlushOnLate = ":clock-jitter=-1";
    private long? _audioOffsetMs;
    private long _lastAudioSenderMs = long.MinValue, _lastAudioMs = long.MinValue;
    private DateTime _audioLateSince = DateTime.MinValue;
    private long _audioDropped, _audioResyncs, _audioRestarts;
    // 卡顿后 VLC 会把声音缓冲永久加大（声音落后于画面），而且无法从外部调小：卡顿过后重启声音播放，缓冲回到正常
    private bool _audioRestartPending;
    private DateTime _lastAudioRestart = DateTime.MinValue;

    private void ResetAudioSync(bool counters = true)
    {
        _audioOffsetMs = null;
        _lastAudioSenderMs = _lastAudioMs = long.MinValue;
        _audioLateSince = DateTime.MinValue;
        _audioRestartPending = false;
        if (counters) _audioDropped = _audioResyncs = _audioRestarts = 0;
    }

    /// <summary>发现声音包来晚了（网络卡顿）：稍后重启一次声音播放（最多每 2 秒一次）。调用方需持有 _gate。</summary>
    private void ScheduleAudioRestart()
    {
        if (_audioRestartPending || DateTime.UtcNow - _lastAudioRestart < TimeSpan.FromSeconds(2)) return;
        _audioRestartPending = true;
        int gen = _generation;
        // 等这一阵迟到的包过去再重启
        _ = Task.Delay(300).ContinueWith(_ => EnqueueVlc(() => RestartAudio(gen)));
    }

    /// <summary>换一个新的声音流重新播放（在 VLC 队列里执行），VLC 的缓冲回到初始的小值。</summary>
    private void RestartAudio(int gen)
    {
        MediaPlayer player;
        Media media;
        LiveMediaInput? oldInput;
        lock (_gate)
        {
            _audioRestartPending = false;
            if (gen != _generation || !Active || _audioPlayer == null || _audioWriter == null) return;
            var info = AudioInfoFor(_audioCt);
            if (info == null) return;
            oldInput = _audioInput;
            var input = new LiveMediaInput(seekable: true);
            _audioInput = input;
            _audioWriter = new MkvLiveWriter(input.Writer);
            _audioWriter.WriteHeader(null, info);
            ResetAudioSync(counters: false); // 新的流重新对齐到“到达后 200ms 播放”
            _audioRestarts++;
            _lastAudioRestart = DateTime.UtcNow;
            media = new Media(VlcRuntime.Instance, input, ":demux=mkv", ":file-caching=0", ":network-caching=0", NoFlushOnLate);
            _media.Add(media);
            player = _audioPlayer;
            player.Volume = _volume;
            player.Mute = _mute;
        }
        oldInput?.Complete(); // 先结束旧输入，否则换媒体时会互相等待
        player.Play(media);
    }

    /// <summary>声音包在本机时间轴上的时间戳；返回 -1 表示丢弃这个包。调用方需持有 _gate。</summary>
    private long AudioMs(long senderMicros)
    {
        long senderMs = senderMicros / 1000;
        long now = ClockMs();
        _audioOffsetMs ??= now + TargetLeadMs - senderMs;
        long duration = _lastAudioSenderMs == long.MinValue ? 0 : Math.Clamp(senderMs - _lastAudioSenderMs, 0, 100);
        _lastAudioSenderMs = senderMs;

        long ms = senderMs + _audioOffsetMs.Value;
        long lead = ms - now;
        if (lead < MinLeadMs)
        {
            var t = DateTime.UtcNow;
            if (_audioLateSince == DateTime.MinValue) _audioLateSince = t;
            if (t - _audioLateSince < TimeSpan.FromSeconds(1))
            {
                _audioDropped++; // 成批迟到的包：丢掉，后面准时的包照常播放
                ScheduleAudioRestart();
                return -1;
            }
            // 持续落后（不是一阵卡顿）：重新对齐，之后的声音按时播放
            _audioOffsetMs += TargetLeadMs - lead;
            ms = now + TargetLeadMs;
            _audioResyncs++;
            _audioLateSince = DateTime.MinValue;
        }
        else
        {
            _audioLateSince = DateTime.MinValue;
            if (lead > MaxLeadMs)
            {
                // 领先太多（声音会比画面晚）：丢掉这个包，并把时间轴往回拉它的长度，后面的包接着连续
                _audioOffsetMs -= duration;
                _audioDropped++;
                return -1;
            }
        }
        if (ms <= _lastAudioMs) return -1; // 时间戳必须递增
        _lastAudioMs = ms;
        return ms;
    }

    /// <summary>看门狗（在 VLC 队列里执行，不会和释放同时进行）：画面一直在到达但不再显示时，重启视频播放。</summary>
    private void CheckVideo()
    {
        Media? media;
        long frames;
        int gen;
        lock (_gate)
        {
            if (!Active || _videoWriter == null || _videoMedia == null) return;
            media = _videoMedia;
            frames = _framesWritten;
            gen = _generation;
        }
        long shown = media.Statistics.DisplayedPictures;
        var now = DateTime.UtcNow;
        if (shown != _lastShown)
        {
            _lastShown = shown;
            _framesAtProgress = frames;
            _lastProgress = now;
            return;
        }
        // 屏幕静止时 iPad 不发画面，不算卡住；收到了新画面（至少 30 帧）却 3 秒没显示才算
        if (frames - _framesAtProgress >= 30 && now - _lastProgress > TimeSpan.FromSeconds(3))
        {
            RestartVideo(gen, frames - _framesAtProgress);
            _lastShown = -1;
            _framesAtProgress = frames;
            _lastProgress = now;
        }
    }

    /// <summary>换一个新的视频流重新播放（在 VLC 队列里执行）。先补发最近关键帧以来的画面，新播放器立即有完整画面。</summary>
    private void RestartVideo(int gen, long stuckFrames)
    {
        MediaPlayer player;
        Media media;
        LiveMediaInput? oldInput;
        lock (_gate)
        {
            if (gen != _generation || !Active || _videoPlayer == null) return;
            if (!_gopValid || _gop.Count == 0)
            {
                // 没有从关键帧开始的完整画面可补发：重启后要等 iPad 的下一个关键帧（可能很久），期间只有黑屏，
                // 不如保留当前播放器（可能自己恢复）。看门狗之后还会再检查。
                if (!_restartSkippedLogged)
                    Log.Warn($"AirPlay 画面停止更新（收到 {stuckFrames} 帧但 3 秒没有显示新画面），没有可补发的关键帧，暂不重启视频播放");
                _restartSkippedLogged = true;
                return;
            }
            _restartSkippedLogged = false;
            Log.Warn($"AirPlay 画面停止更新（收到 {stuckFrames} 帧但 3 秒没有显示新画面），重新启动视频播放，补发最近 {_gop.Count} 帧");
            oldInput = _videoInput;
            var input = new LiveMediaInput(seekable: false);
            _videoInput = input;
            _videoWriter = new TsLiveWriter(input.Writer);
            // 补发的帧时间戳紧挨着排到“现在”，之后的实时画面接着往后
            long t = VideoMs() - _gop.Count;
            foreach (var (nals, key) in _gop) _videoWriter.WriteVideo(nals, t++, key, _sps, _pps);
            media = new Media(VlcRuntime.Instance, input, ":demux=ts", ":file-caching=0", ":network-caching=0", NoFlushOnLate);
            _media.Add(media);
            _videoMedia = media;
            player = _videoPlayer;
        }
        // 先结束旧的输入：播放器换媒体前要等旧的读取线程退出，而它在等数据（不结束就会互相等待，队列卡死）
        oldInput?.Complete();
        player.Play(media); // 已在 VLC 队列里，锁外调用
    }

    private bool StartAudio()
    {
        var info = AudioInfoFor(_audioCt);
        if (info == null)
        {
            Log.Warn($"不支持的 AirPlay 音频格式（ct={_audioCt}）");
            _audioCt = -1;
            return false;
        }
        var input = new LiveMediaInput(seekable: true); // VLC 的 MKV 解析需要回退 seek
        _audioInput = input;
        _audioWriter = new MkvLiveWriter(input.Writer);
        _audioWriter.WriteHeader(null, info);
        int gen = _generation;
        if (_mirroring) PlayAudio(gen, input);
        else ShowWindowAndPlay(gen, input, video: false); // 纯音频（如音乐）：也显示一个窗口，便于知道在投什么
        return true;
    }

    private void EnqueueVlc(Action action)
    {
        lock (_queueLock)
            _vlcQueue = _vlcQueue.ContinueWith(_ =>
            {
                try { action(); }
                catch (Exception ex) { Log.Error($"AirPlay 播放器操作失败：{ex.Message}"); }
            }, TaskScheduler.Default);
    }

    private void PlayAudio(int gen, LiveMediaInput input)
    {
        EnqueueVlc(() =>
        {
            MediaPlayer player;
            Media media;
            lock (_gate)
            {
                if (gen != _generation) return;
                player = _audioPlayer ??= new MediaPlayer(VlcRuntime.Instance);
                player.Volume = _volume;
                player.Mute = _mute;
                media = new Media(VlcRuntime.Instance, input, ":demux=mkv", ":file-caching=0", ":network-caching=0", NoFlushOnLate);
                _media.Add(media);
            }
            // 在锁外调用 Play：它可能要等 UI 线程，而 UI 线程上的音量 / 关闭窗口操作会拿 _gate（互相等待会卡死）。
            // 操作都在同一个 VLC 队列里按顺序执行，之后的停止一定排在这次 Play 后面。
            player.Play(media);
        });
    }

    private void ShowWindowAndPlay(int gen, LiveMediaInput input, bool video)
    {
        var title = $"AirPlay - {_deviceName}";
        var label = video ? null : $"♪ {_deviceName}";
        Application.Current.Dispatcher.BeginInvoke(async () =>
        {
            if (gen != _generation || _disposed) return;
            var player = video
                ? _videoPlayer ??= new MediaPlayer(VlcRuntime.Instance) { EnableHardwareDecoding = true, EnableMouseInput = false, EnableKeyInput = false }
                : _audioPlayer ??= new MediaPlayer(VlcRuntime.Instance);

            if (_window == null)
            {
                var w = new PlayerWindow(player) { Audio = this, CropSource = video ? "airplay" : null };
                w.UserClosed += () =>
                {
                    if (_window == w) _window = null;
                    Log.Info("用户关闭了 AirPlay 窗口，断开投屏");
                    lock (_gate) StopAll();
                    UserClosed?.Invoke();
                };
                _window = w;
            }
            if (video && _srcW > 0) _window.SetSourceSize(_srcW, _srcH);
            _window.SetTitle(label ?? title);
            if (label == null) _window.HideTitle();
            _window.Title = title;
            if (!_window.IsVisible) _window.ShowOn(_settings, Application.Current.MainWindow);
            else _window.Activate();
            await _window.Ready;

            EnqueueVlc(() =>
            {
                Media media;
                lock (_gate)
                {
                    if (gen != _generation) return;
                    media = video
                        ? new Media(VlcRuntime.Instance, input, ":demux=ts", ":file-caching=0", ":network-caching=0", NoFlushOnLate)
                        : new Media(VlcRuntime.Instance, input, ":demux=mkv", ":file-caching=0", ":network-caching=0", NoFlushOnLate);
                    _media.Add(media);
                    if (video) _videoMedia = media;
                    if (!video) { player.Volume = _volume; player.Mute = _mute; }
                }
                player.Play(media); // 锁外调用，原因同 PlayAudio
            });
        });
    }

    /// <summary>停止当前播放并关闭窗口。调用方需持有 _gate。</summary>
    private void StopAll()
    {
        _generation++;
        _videoWriter = null;
        _audioWriter = null;
        _videoInput?.Complete();
        _audioInput?.Complete();
        _videoInput = _audioInput = null;
        _paramsChanged = false;
        _videoMedia = null;
        _videoClock.Reset();
        if (_audioDropped > 0 || _audioResyncs > 0)
            Log.Info($"AirPlay 声音同步：为保持与画面同步丢弃 {_audioDropped} 个声音包，重新对齐 {_audioResyncs} 次，重启声音播放 {_audioRestarts} 次");
        ResetAudioSync();
        _gop.Clear();
        _gopBytes = 0;
        _gopValid = false;
        _restartSkippedLogged = false;
        _watchdog?.Dispose();
        _watchdog = null;

        var vp = _videoPlayer;
        var ap = _audioPlayer;
        var media = _media.ToList();
        _media.Clear();
        EnqueueVlc(() =>
        {
            // 记录解码统计，便于排查（例如有画面没声音）
            foreach (var m in media.OfType<Media>())
            {
                var st = m.Statistics;
                if (st.DecodedVideo > 0 || st.DecodedAudio > 0 || st.DemuxReadBytes > 0)
                    Log.Info($"AirPlay 播放统计：视频解码 {st.DecodedVideo} 帧 / 显示 {st.DisplayedPictures} / 丢弃 {st.LostPictures}，音频解码 {st.DecodedAudio} 块 / 播放 {st.PlayedAudioBuffers} / 丢弃 {st.LostAudioBuffers}");
            }
            vp?.Stop();
            ap?.Stop();
            foreach (var m in media) m.Dispose();
        });

        int gen = _generation;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (gen != _generation) return; // 已有新会话
            var w = _window;
            _window = null;
            w?.CloseByCode();
        });
    }

    /// <summary>
    /// 停止并释放播放器。VLC 的 Stop / Dispose 不能在 UI 线程上同步调用（播放窗口绑定着它，会卡死），
    /// 所以都放进 VLC 队列：StopAll 排进去的 Stop 先执行；释放等播放窗口关闭之后再排进队列。
    /// </summary>
    public void Dispose()
    {
        MediaPlayer? vp, ap;
        lock (_gate)
        {
            _disposed = true;
            _sessionId = null;
            StopAll();
            vp = _videoPlayer;
            ap = _audioPlayer;
            _videoPlayer = _audioPlayer = null;
        }
        if (vp == null && ap == null) return;

        void Release() => EnqueueVlc(() =>
        {
            vp?.Dispose();
            ap?.Dispose();
        });

        // StopAll 已在 UI 线程排了“关闭窗口”；在它之后再释放，窗口就不会再用到已释放的播放器
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(Release);
        else Release();
    }
}
