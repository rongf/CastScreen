using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CastScreen.Core;
using CastScreen.Localization;
using LibVLCSharp.Shared;

namespace CastScreen.Player;

/// <summary>
/// 播放窗口（DLNA 和内置 AirPlay 共用）。
/// 移动鼠标显示控制条（静音、音量、全屏、快捷键、退出），3 秒无操作自动隐藏；全屏时同时隐藏鼠标。
/// 快捷键：双击 / F11 / Alt+Enter / F 切换全屏，Esc 退出全屏，M 静音，↑↓ 或滚轮调音量，C 裁剪画面。
/// </summary>
public partial class PlayerWindow : Window
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private bool _isFullscreen;
    private bool _closingByCode;
    private bool _syncingVolume;
    private Point? _pressPoint;
    private Point _lastMouse;

    // 裁剪
    private readonly MediaPlayer _mp;
    private readonly DispatcherTimer _cropTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private uint _videoW, _videoH;
    private uint _srcW, _srcH;   // 来源直接告诉的画面尺寸（AirPlay），优先于 VLC 报告的尺寸
    private CropRect _appliedCrop = CropRect.None;
    private readonly DispatcherTimer _reapplyTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _reapplyLeft;
    private bool _cropEditing;
    private CropRect _editCrop = CropRect.None;
    private Rect _videoRect; // 编辑时完整画面在覆盖层中的位置

    // 当前生效的窗口相关配置（播放中改设置时只改变化了的部分）
    private string? _appliedScreen;
    private int _appliedW, _appliedH;
    private DisplayMode _appliedMode;
    private bool _counted;

    private static int _openCount;

    /// <summary>打开的播放窗口数量变化（设置窗口据此自动最小化 / 恢复）。</summary>
    public static event Action<int>? OpenCountChanged;

    /// <summary>用户手动关闭播放窗口时触发（视为停止播放）。</summary>
    public event Action? UserClosed;

    /// <summary>视频输出窗口已就绪（之前开始播放会导致 VLC 自己弹出窗口）。</summary>
    public Task Ready => _ready.Task;

    public bool IsFullscreen => _isFullscreen;
    public bool AlwaysOnTop { get; set; }

    /// <summary>控制条调节的音量对象。</summary>
    public IPlayerAudio? Audio { get; set; }

    /// <summary>裁剪设置的来源键（airplay / dlna），为空则不支持裁剪。</summary>
    public string? CropSource { get; set; }

    public PlayerWindow(MediaPlayer mediaPlayer)
    {
        InitializeComponent();
        _mp = mediaPlayer;
        InputMethod.SetIsInputMethodEnabled(this, false);
        InputMethod.SetIsInputMethodEnabled(Overlay, false);
        // 大字模式：只放大控制条、提示等，视频不动
        UiScale.Attach(this, ControlBar, ShortcutPanel, CropHintBorder, CropToolbar, HintBorder, TopBar, TitleText);
        Loaded += (_, _) =>
        {
            Video.MediaPlayer = mediaPlayer;
            BlackenVideoHost();
            _ready.TrySetResult();
            ShowControls();
        };

        _hideTimer.Tick += (_, _) => HideControls();
        _hintTimer.Tick += (_, _) => { HintBorder.Visibility = Visibility.Collapsed; _hintTimer.Stop(); };

        Overlay.MouseMove += OnOverlayMouseMove;
        Overlay.MouseLeftButtonDown += OnOverlayMouseDown;
        Overlay.MouseLeftButtonUp += (_, _) => _pressPoint = null;
        Overlay.MouseWheel += (_, e) => ChangeVolume(e.Delta > 0 ? 5 : -5);
        // 覆盖层位于 LibVLCSharp 创建的独立前景窗口中：键盘事件要挂在那个窗口上，
        // 否则点了控制条按钮（不获取焦点）之后按键收不到
        PreviewKeyDown += OnKey;
        Overlay.Loaded += (_, _) =>
        {
            var host = GetWindow(Overlay);
            if (host != null && host != this)
            {
                host.PreviewKeyDown += OnKey;
                InputMethod.SetIsInputMethodEnabled(host, false); // 播放窗口不需要输入法
            }
        };
        Loc.Changed += UpdateFullscreenButton;

        // 定时检查画面尺寸：首次出画面、旋转（横竖切换）时套用对应的裁剪
        _cropTimer.Tick += (_, _) => CheckVideoSize();
        _cropTimer.Start();
        CropStore.Changed += OnCropStoreChanged;
        CropPresetBox.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new System.Windows.Controls.TextChangedEventHandler((_, _) => UpdateDeletePresetButton()));
        Overlay.SizeChanged += (_, _) => { if (_cropEditing) LayoutCrop(); };
        // 旋转后新尺寸的画面要过一会儿才显示出来：再套用几次裁剪，防止 VLC 换格式时丢掉裁剪
        _reapplyTimer.Tick += (_, _) =>
        {
            if (--_reapplyLeft <= 0) _reapplyTimer.Stop();
            if (!_cropEditing) ApplyCrop(_appliedCrop, quiet: true);
        };

    }

    // ================= 首次显示 / 配置 =================

    /// <summary>按配置在目标屏幕上显示窗口（窗口大小、置顶、全屏）。</summary>
    public void ShowOn(AppSettings s, Window? reference)
    {
        AlwaysOnTop = s.AlwaysOnTop;
        Topmost = s.AlwaysOnTop;
        Width = Math.Max(320, s.WindowWidth);
        Height = Math.Max(180, s.WindowHeight);
        var monitor = Monitors.Resolve(s.PlayerScreen, reference);
        Monitors.CenterOn(this, monitor, Width, Height);
        (_appliedScreen, _appliedW, _appliedH, _appliedMode) = (s.PlayerScreen, s.WindowWidth, s.WindowHeight, s.DisplayMode);
        Show();
        // 全屏：在当前（目标）屏幕上最大化
        if (s.DisplayMode == DisplayMode.Fullscreen) SetFullscreen(true);
        else UpdateFullscreenButton();
        Activate();
        if (!_counted)
        {
            _counted = true;
            OpenCountChanged?.Invoke(++_openCount);
        }
    }

    /// <summary>
    /// 播放中保存了新配置：只应用变化了的部分。
    /// 换屏幕 / 改窗口大小会移动窗口；显示方式只在设置里改了才切换（不覆盖用户在播放时的手动切换）。
    /// </summary>
    public void ApplySettings(AppSettings s)
    {
        AlwaysOnTop = s.AlwaysOnTop;
        bool modeChanged = s.DisplayMode != _appliedMode;
        bool placeChanged = s.PlayerScreen != _appliedScreen || s.WindowWidth != _appliedW || s.WindowHeight != _appliedH;
        (_appliedScreen, _appliedW, _appliedH, _appliedMode) = (s.PlayerScreen, s.WindowWidth, s.WindowHeight, s.DisplayMode);

        if (placeChanged)
        {
            bool wasFullscreen = _isFullscreen;
            if (wasFullscreen) SetFullscreen(false);
            Width = Math.Max(320, s.WindowWidth);
            Height = Math.Max(180, s.WindowHeight);
            Monitors.CenterOn(this, Monitors.Resolve(s.PlayerScreen, Application.Current.MainWindow), Width, Height);
            if (wasFullscreen && !modeChanged) SetFullscreen(true);
        }
        if (!_isFullscreen) Topmost = s.AlwaysOnTop;
        if (modeChanged) SetFullscreen(s.DisplayMode == DisplayMode.Fullscreen);
    }

    public void SetTitle(string? title)
    {
        Title = string.IsNullOrWhiteSpace(title) ? "CastScreen" : $"{title} - CastScreen";
        TopTitle.Text = title ?? "";
        TitleText.Text = title ?? "";
        TitleText.Visibility = Visibility.Visible;
    }

    /// <summary>有视频画面时隐藏居中的标题（纯音频时保留）。</summary>
    public void HideTitle() => TitleText.Visibility = Visibility.Collapsed;

    public void ShowHint(string text)
    {
        HintText.Text = text;
        HintBorder.Visibility = Visibility.Visible;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    // ================= 全屏 =================

    public void SetFullscreen(bool fullscreen)
    {
        if (fullscreen == _isFullscreen) return;
        _isFullscreen = fullscreen;
        if (fullscreen)
        {
            // 先改样式再最大化，才能覆盖任务栏；最大化发生在窗口当前所在的屏幕
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            Topmost = true;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = WindowState.Normal;
            Topmost = AlwaysOnTop;
        }
        UpdateFullscreenButton();
        ShowControls();
    }

    private void UpdateFullscreenButton()
    {
        FullscreenButton.Content = _isFullscreen ? "" : "";
        FullscreenButton.SetResourceReference(ToolTipProperty, _isFullscreen ? "Player.ExitFullscreen" : "Player.Fullscreen");
    }

    // ================= 控制条显示 / 隐藏 =================

    private void ShowControls()
    {
        if (_cropEditing) return;
        SyncVolume();
        ControlBar.Visibility = Visibility.Visible;
        TopBar.Visibility = string.IsNullOrEmpty(TopTitle.Text) ? Visibility.Collapsed : Visibility.Visible;
        Overlay.Cursor = null;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void HideControls()
    {
        _hideTimer.Stop();
        if (ControlBar.IsMouseOver || ShortcutPanel.Visibility == Visibility.Visible)
        {
            _hideTimer.Start(); // 鼠标停在控制条上 / 正在看快捷键时不隐藏
            return;
        }
        ControlBar.Visibility = Visibility.Collapsed;
        TopBar.Visibility = Visibility.Collapsed;
        if (_isFullscreen && !_cropEditing) Overlay.Cursor = Cursors.None;
    }

    // ================= 鼠标 / 键盘 =================

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Overlay);
        if (_cropEditing) { _lastMouse = p; return; }
        if (Math.Abs(p.X - _lastMouse.X) + Math.Abs(p.Y - _lastMouse.Y) > 2) ShowControls();
        _lastMouse = p;

        // 窗口模式下按住拖动画面移动窗口（移动一段距离才开始，避免影响双击）
        if (_pressPoint is { } start && e.LeftButton == MouseButtonState.Pressed && !_isFullscreen
            && (Math.Abs(p.X - start.X) > 4 || Math.Abs(p.Y - start.Y) > 4))
        {
            _pressPoint = null;
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        Overlay.Focus();
        if (_cropEditing) return;
        if (ShortcutPanel.Visibility == Visibility.Visible)
        {
            ShortcutPanel.Visibility = Visibility.Collapsed;
            return;
        }
        if (e.ClickCount == 2)
        {
            _pressPoint = null;
            SetFullscreen(!_isFullscreen);
            e.Handled = true;
            return;
        }
        _pressPoint = e.GetPosition(Overlay);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        // 中文输入法开启时字母键会变成 ImeProcessed，取原始按键
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key
        };
        if (_cropEditing)
        {
            if (e.Key == Key.ImeProcessed) return; // 正在用输入法输入预设名
            if (key == Key.Escape) { EndCropEdit(save: false); e.Handled = true; }
            else if (key == Key.Enter) { EndCropEdit(save: true); e.Handled = true; }
            return;
        }
        switch (key)
        {
            case Key.C:
                BeginCropEdit();
                break;
            case Key.F11:
            case Key.F:
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.Alt:
                SetFullscreen(!_isFullscreen);
                break;
            case Key.Escape:
                if (ShortcutPanel.Visibility == Visibility.Visible) ShortcutPanel.Visibility = Visibility.Collapsed;
                else if (_isFullscreen) SetFullscreen(false);
                break;
            case Key.M:
                ToggleMute();
                break;
            case Key.Up:
                ChangeVolume(5);
                break;
            case Key.Down:
                ChangeVolume(-5);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    // ================= 控制条按钮 =================

    private void OnMuteClick(object sender, RoutedEventArgs e) => ToggleMute();
    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnShortcutsClick(object sender, RoutedEventArgs e) =>
        ShortcutPanel.Visibility = ShortcutPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void OnShortcutPanelClick(object sender, MouseButtonEventArgs e)
    {
        ShortcutPanel.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        VolumeText.Text = ((int)VolumeSlider.Value).ToString();
        if (_syncingVolume || Audio == null) return;
        Audio.Volume = (int)VolumeSlider.Value;
        if (Audio.Mute && VolumeSlider.Value > 0) Audio.Mute = false;
        UpdateMuteIcon();
    }

    private void ToggleMute()
    {
        if (Audio == null) return;
        Audio.Mute = !Audio.Mute;
        UpdateMuteIcon();
        ShowHint(Loc.T(Audio.Mute ? "Player.Muted" : "Player.Unmuted"));
        ShowControls();
    }

    private void ChangeVolume(int delta)
    {
        if (Audio == null) return;
        var v = Math.Clamp(Audio.Volume + delta, 0, 100);
        Audio.Volume = v;
        if (Audio.Mute) Audio.Mute = false;
        SyncVolume();
        ShowHint(Loc.F("Player.VolumeHint", v));
        ShowControls();
    }

    /// <summary>从播放器读取当前音量（对方 App 也可能改了音量）。</summary>
    private void SyncVolume()
    {
        if (Audio == null) return;
        _syncingVolume = true;
        VolumeSlider.Value = Audio.Volume;
        VolumeText.Text = Audio.Volume.ToString();
        _syncingVolume = false;
        UpdateMuteIcon();
    }

    private void UpdateMuteIcon()
    {
        bool muted = Audio?.Mute == true || Audio?.Volume == 0;
        MuteButton.Content = muted ? "" : "";
        MuteButton.SetResourceReference(ToolTipProperty, muted ? "Player.Unmute" : "Player.Mute");
    }

    // ================= 裁剪 =================

    private bool TryGetVideoSize(out uint w, out uint h)
    {
        w = h = 0;
        if (_srcW > 0 && _srcH > 0)
        {
            w = _srcW;
            h = _srcH;
            return true;
        }
        try { return _mp.Size(0, ref w, ref h) && w > 0 && h > 0; }
        catch { return false; }
    }

    /// <summary>画面尺寸变化（开始出画面 / 旋转 / 换节目）时套用保存的裁剪。</summary>
    private void CheckVideoSize()
    {
        if (CropSource == null) return;
        if (!TryGetVideoSize(out var w, out var h)) return;
        if (w == _videoW && h == _videoH) return;
        Log.Info($"画面尺寸：{w}×{h}");
        bool rotated = _videoW != 0;
        if (_cropEditing) EndCropEdit(save: false); // 编辑中旋转了：旧的编辑框已经不对，取消
        _videoW = w;
        _videoH = h;
        ApplyCrop(CropStore.Get(CropStore.Key(CropSource, w, h)));
        if (rotated)
        {
            _reapplyLeft = 3;
            _reapplyTimer.Stop();
            _reapplyTimer.Start();
        }
    }

    /// <summary>来源（AirPlay）报告了新的画面尺寸，比如设备旋转。</summary>
    public void SetSourceSize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        _srcW = (uint)width;
        _srcH = (uint)height;
        CheckVideoSize();
    }

    /// <summary>让 VLC 只显示裁剪后的区域（会自动放大填满窗口）。</summary>
    private void ApplyCrop(CropRect c, bool quiet = false)
    {
        if (_videoW == 0 || _videoH == 0) return;
        _appliedCrop = c;
        if (c.IsEmpty)
        {
            _mp.CropGeometry = null;
            _mp.AspectRatio = null;
            return;
        }
        int x = (int)Math.Round(c.Left * _videoW), y = (int)Math.Round(c.Top * _videoH);
        int cw = (int)Math.Round((1 - c.Left - c.Right) * _videoW), ch = (int)Math.Round((1 - c.Top - c.Bottom) * _videoH);
        cw = Math.Max(16, cw);
        ch = Math.Max(16, ch);
        // 用“左+上+右+下”裁边格式：VLC 3 的“宽x高+X+Y”格式在竖屏画面上会算错（显示成很宽的细条）
        int r = Math.Max(0, (int)_videoW - x - cw), b = Math.Max(0, (int)_videoH - y - ch);
        _mp.CropGeometry = $"{x}+{y}+{r}+{b}";
        if (!quiet) Log.Info($"裁剪：画面 {_videoW}×{_videoH}，区域 {_mp.CropGeometry}");
    }

    /// <summary>设置界面清除了裁剪：当前正在用这个裁剪就立即生效。</summary>
    private void OnCropStoreChanged(string key) => Dispatcher.BeginInvoke(() =>
    {
        if (CropSource == null || _cropEditing || _videoW == 0) return;
        var mine = CropStore.Key(CropSource, _videoW, _videoH);
        if (key == "*" || key == mine) ApplyCrop(CropStore.Get(mine));
    });

    private void OnCropClick(object sender, RoutedEventArgs e) => BeginCropEdit();

    private void BeginCropEdit()
    {
        if (CropSource == null || _cropEditing) return;
        if (!TryGetVideoSize(out var w, out var h))
        {
            ShowHint(Loc.T("Player.NoVideo"));
            return;
        }
        _videoW = w;
        _videoH = h;
        var key = CropStore.Key(CropSource, w, h);
        _editCrop = CropStore.Get(key);
        _fillingPresets = true;
        CropPresetBox.ItemsSource = CropStore.Presets().Select(p => p.Name).ToList();
        CropPresetBox.Text = CropStore.GetAssignment(key)?.Preset ?? "";
        _fillingPresets = false;
        UpdateDeletePresetButton();
        _fillingPresets = true;
        CropLockBox.IsChecked = CropStore.LockToDisplay;
        _fillingPresets = false;
        _mp.CropGeometry = null; // 编辑时显示完整画面
        _mp.AspectRatio = null;
        _cropEditing = true;
        ShortcutPanel.Visibility = Visibility.Collapsed;
        ControlBar.Visibility = Visibility.Collapsed;
        TopBar.Visibility = Visibility.Collapsed;
        Overlay.Cursor = null;
        CropLayer.Visibility = Visibility.Visible;
        LayoutCrop();
    }

    private void EndCropEdit(bool save)
    {
        if (!_cropEditing) return;
        _cropEditing = false;
        CropLayer.Visibility = Visibility.Collapsed;
        var key = CropStore.Key(CropSource!, _videoW, _videoH);
        var name = CropPresetBox.Text.Trim();
        if (save)
        {
            if (name.Length > 0) CropStore.SavePresetAndUse(key, name, _editCrop);
            else CropStore.SetCustom(key, _editCrop);
        }
        ApplyCrop(CropStore.Get(key));
        if (save)
            ShowHint(name.Length > 0 ? Loc.F("Player.CropPresetSaved", name)
                                     : Loc.T(_editCrop.IsEmpty ? "Player.CropCleared" : "Player.CropSaved"));
        ShowControls();
    }

    private void OnCropDone(object sender, RoutedEventArgs e) => EndCropEdit(save: true);
    private void OnCropCancel(object sender, RoutedEventArgs e) => EndCropEdit(save: false);

    private void OnCropReset(object sender, RoutedEventArgs e)
    {
        _editCrop = CropRect.None;
        LayoutCrop();
        if (CropLockBox.IsChecked == true) FitEditCropToDisplay();
    }

    private bool _fillingPresets;

    /// <summary>在下拉框里选了已有预设：裁剪框跳到该预设的位置。</summary>
    private void OnCropPresetSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_fillingPresets) return;
        Dispatcher.BeginInvoke(UpdateDeletePresetButton);
        if (CropPresetBox.SelectedItem is not string name) return;
        var preset = CropStore.Presets().FirstOrDefault(p => p.Name == name);
        if (preset.Name == null) return;
        _editCrop = preset.Rect;
        LayoutCrop();
    }


    /// <summary>还没有预设时不弹出空白的下拉列表。</summary>
    private void OnPresetDropDown(object? sender, EventArgs e)
    {
        if (CropPresetBox.Items.Count == 0)
        {
            CropPresetBox.IsDropDownOpen = false;
            ShowHint(Loc.T("Player.CropNoPresets"));
        }
    }

    /// <summary>输入框里的名字是已有预设时，才能删除。</summary>
    private void UpdateDeletePresetButton()
    {
        var name = CropPresetBox.Text.Trim();
        DeletePresetButton.IsEnabled = name.Length > 0 && CropStore.Presets().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private void OnDeletePreset(object sender, RoutedEventArgs e)
    {
        var name = CropPresetBox.Text.Trim();
        CropStore.DeletePreset(name);
        _fillingPresets = true;
        CropPresetBox.ItemsSource = CropStore.Presets().Select(p => p.Name).ToList();
        CropPresetBox.Text = "";
        _fillingPresets = false;
        UpdateDeletePresetButton();
        ShowHint(Loc.F("Player.CropPresetDeleted", name));
    }

    /// <summary>根据当前裁剪比例摆放遮罩、白框和拖动柄。</summary>
    private void LayoutCrop()
    {
        double W = Overlay.ActualWidth, H = Overlay.ActualHeight;
        if (W <= 0 || H <= 0 || _videoW == 0) return;

        // VLC 按比例缩放并居中显示完整画面
        double aspect = (double)_videoW / _videoH;
        double dw = W, dh = W / aspect;
        if (dh > H) { dh = H; dw = H * aspect; }
        _videoRect = new Rect((W - dw) / 2, (H - dh) / 2, dw, dh);

        var c = _editCrop;
        double x = _videoRect.X + c.Left * dw, y = _videoRect.Y + c.Top * dh;
        double w = dw * (1 - c.Left - c.Right), h = dh * (1 - c.Top - c.Bottom);

        void Place(FrameworkElement el, double l, double t, double ew, double eh)
        {
            Canvas.SetLeft(el, l);
            Canvas.SetTop(el, t);
            el.Width = Math.Max(0, ew);
            el.Height = Math.Max(0, eh);
        }

        // 遮罩覆盖整个窗口中选区以外的部分
        Place(MaskTop, 0, 0, W, y);
        Place(MaskBottom, 0, y + h, W, H - y - h);
        Place(MaskLeft, 0, y, x, h);
        Place(MaskRight, x + w, y, W - x - w, h);
        Place(CropFrame, x, y, w, h);
        Place(ThumbMove, x + 12, y + 12, w - 24, h - 24);

        const double grip = 18; // 边缘可拖动的宽度
        Place(ThumbTop, x, y - grip / 2, w, grip);
        Place(ThumbBottom, x, y + h - grip / 2, w, grip);
        Place(ThumbLeft, x - grip / 2, y, grip, h);
        Place(ThumbRight, x + w - grip / 2, y, grip, h);
    }

    private void OnCropDrag(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (_videoRect.Width <= 0) return;
        double dx = e.HorizontalChange / _videoRect.Width, dy = e.VerticalChange / _videoRect.Height;
        const double minKeep = 0.1; // 至少保留 10% 的画面
        var c = _editCrop;
        double l = c.Left, t = c.Top, r = c.Right, b = c.Bottom;

        if (sender == ThumbTop) t = Math.Clamp(t + dy, 0, 1 - b - minKeep);
        else if (sender == ThumbBottom) b = Math.Clamp(b - dy, 0, 1 - t - minKeep);
        else if (sender == ThumbLeft) l = Math.Clamp(l + dx, 0, 1 - r - minKeep);
        else if (sender == ThumbRight) r = Math.Clamp(r - dx, 0, 1 - l - minKeep);
        else if (sender == ThumbMove)
        {
            dx = Math.Clamp(dx, -l, r);
            dy = Math.Clamp(dy, -t, b);
            l += dx; r -= dx; t += dy; b -= dy;
        }
        _editCrop = new CropRect(l, t, r, b);
        if (CropLockBox.IsChecked == true && sender != ThumbMove)
            _editCrop = LockToDisplay(_editCrop, horizontal: sender == ThumbLeft || sender == ThumbRight,
                                      keepRight: sender == ThumbLeft, keepBottom: sender == ThumbTop);
        LayoutCrop();
    }

    /// <summary>
    /// 最终显示区域（窗口；全屏时为屏幕）的长宽比，换算成画面比例空间里的“宽 / 高”：
    /// 选框的 宽比例 / 高比例 = 它时，裁剪后的画面正好填满显示区域。
    /// </summary>
    private double DisplayRatio()
    {
        double W = Overlay.ActualWidth, H = Overlay.ActualHeight;
        if (W <= 0 || H <= 0 || _videoW == 0 || _videoH == 0) return 0;
        return W / H * _videoH / _videoW;
    }

    /// <summary>
    /// 按显示区域比例修正选框。horizontal：拖的是左右边（按宽度算高度，否则按高度算宽度）；
    /// 被拖动边的对边保持不动，另一个方向以原中心为准，超出画面时整体缩小。
    /// </summary>
    private CropRect LockToDisplay(CropRect c, bool horizontal, bool keepRight, bool keepBottom)
    {
        double k = DisplayRatio();
        if (k <= 0) return c;
        const double minKeep = 0.1;
        double l = c.Left, t = c.Top, r = c.Right, b = c.Bottom;
        double fw = 1 - l - r, fh = 1 - t - b;
        if (horizontal) fh = fw / k; else fw = fh * k;
        // 不能超出画面，也不能太小
        double s = Math.Min(1, Math.Min(1 / fw, 1 / fh));
        fw *= s; fh *= s;
        double grow = Math.Max(1, Math.Max(minKeep / fw, minKeep / fh));
        fw = Math.Min(1, fw * grow); fh = Math.Min(1, fh * grow);

        if (horizontal)
        {
            if (keepRight) l = 1 - r - fw; else r = 1 - l - fw;
            if (l < 0) { l = 0; r = 1 - fw; }
            if (r < 0) { r = 0; l = 1 - fw; }
            double cy = (t + 1 - b) / 2;
            t = Math.Clamp(cy - fh / 2, 0, 1 - fh);
            b = 1 - t - fh;
        }
        else
        {
            if (keepBottom) t = 1 - b - fh; else b = 1 - t - fh;
            if (t < 0) { t = 0; b = 1 - fh; }
            if (b < 0) { b = 0; t = 1 - fh; }
            double cx = (l + 1 - r) / 2;
            l = Math.Clamp(cx - fw / 2, 0, 1 - fw);
            r = 1 - l - fw;
        }
        return new CropRect(Math.Max(0, l), Math.Max(0, t), Math.Max(0, r), Math.Max(0, b));
    }

    /// <summary>打开锁定：把当前选框收缩成显示区域的比例（保持中心）。</summary>
    private void FitEditCropToDisplay()
    {
        double k = DisplayRatio();
        if (k <= 0) return;
        var c = _editCrop;
        double fw = 1 - c.Left - c.Right, fh = 1 - c.Top - c.Bottom;
        double cx = c.Left + fw / 2, cy = c.Top + fh / 2;
        if (fw / fh > k) fw = fh * k; else fh = fw / k;
        double l = Math.Clamp(cx - fw / 2, 0, 1 - fw), t = Math.Clamp(cy - fh / 2, 0, 1 - fh);
        _editCrop = new CropRect(l, t, Math.Max(0, 1 - l - fw), Math.Max(0, 1 - t - fh));
        LayoutCrop();
    }

    private void OnCropLockChanged(object sender, RoutedEventArgs e)
    {
        if (_fillingPresets) return;
        CropStore.LockToDisplay = CropLockBox.IsChecked == true;
        if (_cropEditing && CropStore.LockToDisplay) FitEditCropToDisplay();
    }

    // ================= 关闭 =================

    /// <summary>
    /// 由程序关闭（停止播放 / 播放结束）。每次播放都新建窗口而不是 Hide 复用：
    /// LibVLCSharp.WPF 的透明覆盖层是独立窗口，Hide 主窗口时它不会跟着隐藏，会残留在屏幕上挡住鼠标。
    /// </summary>
    public void CloseByCode()
    {
        _closingByCode = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        Loc.Changed -= UpdateFullscreenButton;
        CropStore.Changed -= OnCropStoreChanged;
        if (_counted)
        {
            _counted = false;
            OpenCountChanged?.Invoke(--_openCount);
        }
        _hideTimer.Stop();
        _hintTimer.Stop();
        _cropTimer.Stop();
        _reapplyTimer.Stop();
        Video.MediaPlayer = null; // 与 VLC 解绑，避免它继续往已销毁的窗口画
        Video.Dispose();
        base.OnClosed(e);
        if (!_closingByCode) UserClosed?.Invoke();
    }

    /// <summary>
    /// LibVLCSharp 的视频宿主是一个系统 "static" 窗口，没有画面时（VLC 的视频窗口还没建好 / 刚重建）
    /// 显示系统默认的浅灰色，看起来像白屏。改成黑色矩形（SS_BLACKRECT）。
    /// </summary>
    private void BlackenVideoHost()
    {
        if (Video.Template?.FindName("PART_PlayerHost", Video) is not System.Windows.Interop.HwndHost host || host.Handle == IntPtr.Zero)
            return;
        const int GWL_STYLE = -16, SS_TYPEMASK = 0x1F, SS_BLACKRECT = 0x04;
        long style = GetWindowLongPtr(host.Handle, GWL_STYLE).ToInt64();
        SetWindowLongPtr(host.Handle, GWL_STYLE, new IntPtr((style & ~SS_TYPEMASK) | SS_BLACKRECT));
        InvalidateRect(host.Handle, IntPtr.Zero, true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr rect, bool erase);
}
