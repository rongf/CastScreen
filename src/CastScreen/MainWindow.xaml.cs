using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CastScreen.AirPlay.Native;
using CastScreen.Core;
using CastScreen.Dlna;
using CastScreen.Localization;
using CastScreen.Miracast;
using CastScreen.Player;

namespace CastScreen;

/// <summary>
/// 主界面：选一种投屏方式（只运行这一种）+ 一张设置卡片。
/// 设置修改后自动生效：设备名 / 分辨率 / 帧率 / 端口需要重启接收，其余直接应用到播放窗口。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
    private static readonly Brush Gray = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
    private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));

    private AppSettings _settings;
    private readonly AirPlayService _airPlay = new();
    private PlayerController? _player;
    private DlnaRenderer? _dlna;
    private readonly TrayIcon _tray;
    private readonly DispatcherTimer _miracastTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private bool _running;          // 当前协议是否在运行（用户可以停止）
    private int _startVersion;      // 每次启动 / 停止 +1：启动过程中等待时被新的启动 / 停止取代，就不再继续
    private Task<PlayerController>? _playerTask; // DLNA 播放器只创建一次（创建时要初始化 VLC，可能要几秒）
    private bool _miracastOpened;   // 无线显示器是我们打开的（切换 / 停止 / 退出时关闭）
    private bool _miracastSeen;     // 启动后已经看到它在运行（之后消失才算用户关掉了）
    private DateTime _miracastLaunchedAt;
    private bool _loading;          // 正在把配置填到界面上，不触发自动保存
    private string _statusKey = "Status.Stopped";
    private string? _lastMonitor;
    private bool _hiddenForPlayback;

    private sealed record Item(string Value, string Name)
    {
        public override string ToString() => Name; // 无障碍 / 自动化读取的名字
    }

    /// <summary>预设分辨率（值，文字键）。"auto" 跟随播放屏幕，"custom" 自定义。</summary>
    private static readonly (string Value, string Key)[] ResolutionPresets =
    [
        ("auto", "Main.ResAuto"),
        ("1280x720", "Main.Res720"),
        ("1920x1080", "Main.Res1080"),
        ("2560x1440", "Main.Res1440"),
        ("3840x2160", "Main.Res2160"),
        ("2048x1536", "Main.ResIpad"),
        ("custom", "Main.ResCustom"),
    ];

    public MainWindow()
    {
        InitializeComponent();
        _settings = AppSettings.Load();

        var languages = Loc.Languages.Select(l => new Item(l.Code, l.Name)).ToList();
        LanguageBox.ItemsSource = languages;
        LanguageBox.SelectedItem = languages.FirstOrDefault(l => l.Value == Loc.Current);

        LoadToUi(_settings);
        HookAutoApply();
        LargeTextButton.IsChecked = UiScale.Large;
        UiScale.Attach(this);
        SetStatus("Status.Stopped", Gray);
        RefreshEnvironmentInfo();

        Loc.Changed += OnLanguageApplied;
        PlayerWindow.OpenCountChanged += OnPlayerCountChanged;
        CropStore.Changed += _ => Dispatcher.BeginInvoke(RefreshCropBoxes);
        _tray = new TrayIcon(ShowSettings, Close);
        _miracastTimer.Tick += (_, _) => CheckMiracastReceiver();

        // “跟随播放屏幕”的分辨率取决于本窗口在哪个屏幕：加载后、移到别的屏幕后刷新
        LocationChanged += (_, _) =>
        {
            var m = Monitors.Resolve(Monitors.FollowMainWindow, this).DeviceName;
            if (m != _lastMonitor) { _lastMonitor = m; RefreshResolutionNames(); }
        };

        Loaded += (_, _) =>
        {
            _lastMonitor = Monitors.Resolve(Monitors.FollowMainWindow, this).DeviceName;
            RefreshResolutionNames();
            Log.Info($"配置文件：{AppSettings.FilePath}");
            if (_settings.AutoStartReceivers) StartAll();
        };
    }

    // ================= 配置 <-> 界面 =================

    private void LoadToUi(AppSettings s)
    {
        _loading = true;
        AirPlayRadio.IsChecked = s.Protocol == CastProtocol.AirPlay;
        DlnaRadio.IsChecked = s.Protocol == CastProtocol.Dlna;
        MiracastRadio.IsChecked = s.Protocol == CastProtocol.Miracast;

        DeviceNameBox.Text = s.DeviceName;
        FillResolutions(s.AirPlayResolution);
        FpsBox.Text = s.AirPlayFps.ToString();
        DlnaPortBox.Text = s.DlnaPort.ToString();
        WindowModeRadio.IsChecked = s.DisplayMode == DisplayMode.Window;
        FullscreenModeRadio.IsChecked = s.DisplayMode == DisplayMode.Fullscreen;
        FillScreens(s.PlayerScreen);
        WidthBox.Text = s.WindowWidth.ToString();
        HeightBox.Text = s.WindowHeight.ToString();
        TopmostBox.IsChecked = s.AlwaysOnTop;
        AutoStartBox.IsChecked = s.AutoStartReceivers;
        HideBox.IsChecked = s.HideWhilePlaying;
        _loading = false;
        UpdateProtocolView();
    }

    private bool ReadFromUi(out AppSettings s, out string errorKey)
    {
        s = _settings.Clone();
        errorKey = "";
        s.Protocol = SelectedProtocol();

        var name = DeviceNameBox.Text.Trim();
        if (name.Length == 0) { errorKey = "Err.DeviceName"; return false; }
        s.DeviceName = name;

        var res = (ResolutionBox.SelectedItem as Item)?.Value ?? "1920x1080";
        if (res == "custom")
        {
            if (!int.TryParse(ResWidthBox.Text, out var rw) || !int.TryParse(ResHeightBox.Text, out var rh)
                || rw is < 320 or > 7680 || rh is < 240 or > 4320)
            { errorKey = "Err.Resolution"; return false; }
            res = $"{rw}x{rh}";
        }
        s.AirPlayResolution = res;
        if (!int.TryParse(FpsBox.Text, out var fps) || fps is < 1 or > 120) { errorKey = "Err.Fps"; return false; }
        s.AirPlayFps = fps;
        if (!int.TryParse(DlnaPortBox.Text, out var port) || port is < 1024 or > 65535) { errorKey = "Err.Port"; return false; }
        s.DlnaPort = port;

        s.DisplayMode = FullscreenModeRadio.IsChecked == true ? DisplayMode.Fullscreen : DisplayMode.Window;
        s.PlayerScreen = (ScreenBox.SelectedItem as Item)?.Value ?? Monitors.FollowMainWindow;
        if (!int.TryParse(WidthBox.Text, out var w) || w < 320 || !int.TryParse(HeightBox.Text, out var h) || h < 180)
        { errorKey = "Err.Size"; return false; }
        s.WindowWidth = w;
        s.WindowHeight = h;
        s.AlwaysOnTop = TopmostBox.IsChecked == true;
        s.AutoStartReceivers = AutoStartBox.IsChecked == true;
        s.HideWhilePlaying = HideBox.IsChecked == true;
        s.Language = Loc.Current;
        return true;
    }

    private CastProtocol SelectedProtocol() =>
        DlnaRadio.IsChecked == true ? CastProtocol.Dlna : MiracastRadio.IsChecked == true ? CastProtocol.Miracast : CastProtocol.AirPlay;

    /// <summary>设置卡片里只显示当前协议用得到的行（顺序固定）。</summary>
    private void UpdateProtocolView()
    {
        var p = SelectedProtocol();
        bool player = p != CastProtocol.Miracast; // Miracast 由系统窗口显示，播放窗口相关设置用不上
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;

        DeviceNameRow.Visibility = V(player);
        ResolutionRow.Visibility = V(p == CastProtocol.AirPlay);
        PortRow.Visibility = V(p == CastProtocol.Dlna);
        DisplayRow.Visibility = V(player);
        SizeRow.Visibility = V(player);
        CropRow.Visibility = V(player);
        HideBox.Visibility = V(player);
        MiracastRow.Visibility = V(p == CastProtocol.Miracast);
        UpdateCustomResPanel();
        UpdateHowTo();
        RefreshCropBoxes();
    }

    // ================= 自动生效 =================

    /// <summary>所有设置控件改动后自动保存并生效（文本框在离开或按回车时）。</summary>
    private void HookAutoApply()
    {
        foreach (var tb in new[] { DeviceNameBox, ResWidthBox, ResHeightBox, DlnaPortBox, WidthBox, HeightBox })
        {
            tb.LostKeyboardFocus += (_, _) => ApplyFromUi();
            tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyFromUi(); };
        }
        FpsBox.LostKeyboardFocus += (_, _) => ApplyFromUi();
        FpsBox.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(ApplyFromUi);
        ResolutionBox.SelectionChanged += (_, _) => { UpdateCustomResPanel(); ApplyFromUi(); };
        ScreenBox.SelectionChanged += (_, e) =>
        {
            if (e.AddedItems.Count > 0 && ResolutionBox.ItemsSource != null) RefreshResolutionNames(); // 跟随屏幕的分辨率文字
            ApplyFromUi();
        };
        foreach (var t in new ToggleButton[] { WindowModeRadio, FullscreenModeRadio })
            t.Checked += (_, _) => ApplyFromUi();
        foreach (var c in new[] { TopmostBox, AutoStartBox, HideBox })
        {
            c.Checked += (_, _) => ApplyFromUi();
            c.Unchecked += (_, _) => ApplyFromUi();
        }
        CropLandBox.SelectionChanged += OnCropChoiceChanged;
        CropPortBox.SelectionChanged += OnCropChoiceChanged;
    }

    private void ApplyFromUi()
    {
        if (_loading || !IsLoaded) return;
        if (!ReadFromUi(out var s, out var errorKey))
        {
            ErrorText.Text = Loc.T(errorKey);
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        ErrorText.Visibility = Visibility.Collapsed;
        if (JsonSerializer.Serialize(s) == JsonSerializer.Serialize(_settings)) return; // 没有变化

        bool restart = _running && NeedsRestart(_settings, s);
        _settings = s;
        _settings.Save();
        if (restart)
        {
            Log.Info("设置已更改，重新启动接收");
            StartAll();
        }
        else
        {
            // 播放窗口相关的设置：直接应用到正在播放的窗口，不打断投屏
            _player?.UpdateSettings(s);
            _airPlay.UpdateSettings(s);
        }
    }

    /// <summary>这些设置要重启接收服务才能生效（会中断正在进行的投屏）。</summary>
    private static bool NeedsRestart(AppSettings a, AppSettings b) =>
        a.Protocol != b.Protocol || a.DeviceName != b.DeviceName
        || a.AirPlayResolution != b.AirPlayResolution || a.AirPlayFps != b.AirPlayFps || a.DlnaPort != b.DlnaPort;

    /// <summary>点了另一个投屏方式：立即切换（只运行这一种）。</summary>
    private void OnProtocolChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        UpdateProtocolView();
        if (!ReadFromUi(out var s, out var errorKey))
        {
            ErrorText.Text = Loc.T(errorKey);
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        _settings = s;
        _settings.Save();
        Log.Info($"切换投屏方式：{s.Protocol}");
        StartAll();
    }

    // ================= 启动 / 停止 =================

    /// <summary>只启动当前选中的投屏方式（其它方式先全部停止）。</summary>
    private async void StartAll()
    {
        StopAll();
        int version = ++_startVersion;
        bool Superseded() => version != _startVersion; // 等待期间用户又切换了方式 / 点了停止
        _running = true;
        RunButton.IsEnabled = false;
        try
        {
            switch (_settings.Protocol)
            {
                case CastProtocol.Dlna:
                    try
                    {
                        // 首次初始化 LibVLC 要扫描插件，可能要几秒，放到后台线程避免界面卡住
                        if (_player == null)
                        {
                            SetStatus("Status.Starting", Gray);
                            var settings = _settings;
                            _playerTask ??= Task.Run(() => new PlayerController(settings));
                            try { _player = await _playerTask; }
                            catch
                            {
                                _playerTask = null; // 失败了下次重新创建，而不是一直返回同一个错误
                                throw;
                            }
                            if (Superseded()) return;
                        }
                        _player.UpdateSettings(_settings);
                        _dlna = new DlnaRenderer(_player, _settings.DeviceName, _settings.DlnaUuid, _settings.DlnaPort);
                        _dlna.Start();
                        SetStatus("Status.Running", Green);
                    }
                    catch (Exception ex)
                    {
                        if (Superseded()) return;
                        Log.Error($"DLNA 启动失败：{ex.Message}");
                        _dlna?.Dispose();
                        _dlna = null;
                        _running = false;
                        SetStatus("Status.Failed", Red);
                    }
                    break;

                case CastProtocol.AirPlay:
                    SetStatus("Status.Starting", Gray);
                    bool ok;
                    try
                    {
                        await Task.Run(() => _ = VlcRuntime.Instance); // AirPlay 也用 VLC 播放
                        if (Superseded()) return;
                        ok = _airPlay.Start(_settings);
                    }
                    catch (Exception ex)
                    {
                        if (Superseded()) return;
                        Log.Error($"AirPlay 启动失败（播放组件初始化失败）：{ex.Message}");
                        ok = false;
                    }
                    if (!ok) _running = false;
                    SetStatus(ok ? "Status.Running" : "Status.Failed", ok ? Green : Red);
                    break;

                case CastProtocol.Miracast:
                    if (!MiracastHelper.IsInstalled)
                    {
                        SetStatus("Status.NotInstalled", Red);
                        break;
                    }
                    // 只有“无线显示器”打开时，这台电脑才能被搜到
                    _miracastSeen = MiracastHelper.IsReceiverRunning;
                    _miracastLaunchedAt = DateTime.UtcNow;
                    if (!_miracastSeen)
                    {
                        MiracastHelper.LaunchReceiver();
                        _miracastOpened = true;
                        Log.Info("已打开系统“无线显示器”，等待 Miracast 设备连接");
                    }
                    SetStatus("Status.MiracastOpened", Green);
                    _miracastTimer.Start();
                    break;
            }
        }
        finally
        {
            RefreshEnvironmentInfo();
            RunButton.IsEnabled = true;
        }
    }

    private void StopAll()
    {
        _startVersion++; // 让还在等待中的启动作废
        _running = false;
        _airPlay.Stop();
        _player?.Stop();
        _dlna?.Dispose();
        _dlna = null;
        _miracastTimer.Stop();
        if (_miracastOpened)
        {
            MiracastHelper.CloseReceiver(); // 切换到其它方式 / 停止时关掉我们打开的“无线显示器”
            _miracastOpened = false;
        }
        SetStatus("Status.Stopped", Gray);
    }

    /// <summary>用户自己关掉了“无线显示器”窗口：状态改为未运行。</summary>
    private void CheckMiracastReceiver()
    {
        if (_settings.Protocol != CastProtocol.Miracast || !_running) { _miracastTimer.Stop(); return; }
        if (MiracastHelper.IsReceiverRunning)
        {
            _miracastSeen = true;
            return;
        }
        // 刚打开时它可能还没启动起来（经资源管理器异步启动，慢的电脑要好几秒）：
        // 只有曾经看到它在运行、或者等了 15 秒还没出现，才认为已关闭
        if (_miracastSeen || DateTime.UtcNow - _miracastLaunchedAt > TimeSpan.FromSeconds(15))
        {
            _miracastOpened = false;
            _running = false;
            _miracastTimer.Stop();
            SetStatus("Status.Stopped", Gray);
        }
    }

    private void OnRunToggle(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            StopAll();
            Log.Info("已停止接收");
        }
        else
        {
            StartAll();
        }
    }

    private void SetStatus(string key, Brush color)
    {
        _statusKey = key;
        StatusDot.Fill = color;
        StatusText.Text = Loc.T(key);
        RunButton.Content = Loc.T(_running ? "Main.Stop" : "Main.Start");
    }

    /// <summary>“怎么连接”的一句话说明。</summary>
    private void UpdateHowTo()
    {
        var name = DeviceNameBox.Text.Trim();
        HowToText.Text = SelectedProtocol() switch
        {
            CastProtocol.AirPlay => Loc.F("Main.HowAirPlay", name),
            CastProtocol.Dlna => Loc.F("Main.HowDlna", name),
            _ => Loc.T("Main.HowMiracast"),
        };
    }

    private void OnDeviceNameChanged(object sender, TextChangedEventArgs e)
    {
        if (HowToText != null) UpdateHowTo();
    }

    private void RefreshEnvironmentInfo()
    {
        var ips = SsdpServer.LocalAddresses().Select(a => a.Ip.ToString()).ToList();
        AddressText.Text = Loc.F("Main.Subtitle", ips.Count > 0 ? string.Join("  ", ips) : Loc.T("Main.NoNetwork"));
        MiracastInstallButton.Visibility = MiracastHelper.IsInstalled ? Visibility.Collapsed : Visibility.Visible;
    }

    // ================= 下拉框内容 =================

    /// <summary>屏幕下拉框："跟随本窗口" + 每个显示器。</summary>
    private void FillScreens(string selected)
    {
        var items = new List<Item> { new(Monitors.FollowMainWindow, Loc.T("Main.ScreenAuto")) };
        foreach (var m in Monitors.All())
            items.Add(new(m.DeviceName, Loc.F("Main.ScreenItem", m.Index, m.Primary ? Loc.T("Main.Primary") : "", m.Bounds.Width, m.Bounds.Height)));
        if (items.All(i => i.Value != selected)) items.Add(new(selected, selected.TrimStart('\\', '.'))); // 未连接的显示器也保留
        bool was = _loading;
        _loading = true;
        ScreenBox.ItemsSource = items;
        ScreenBox.SelectedItem = items.First(i => i.Value == selected);
        _loading = was;
    }

    private void OnScreenDropDown(object? sender, EventArgs e) =>
        FillScreens((ScreenBox.SelectedItem as Item)?.Value ?? Monitors.FollowMainWindow); // 打开时刷新（可能插拔了显示器）

    /// <summary>分辨率下拉框：预设 + 自定义。不在预设里的值显示为“自定义”并填入宽高。</summary>
    private void FillResolutions(string value)
    {
        var auto = AirPlayService.ResolveResolution("auto", (ScreenBox.SelectedItem as Item)?.Value, this);
        var items = ResolutionPresets
            .Select(p => new Item(p.Value, p.Value == "auto" ? Loc.F(p.Key, $"{auto.W}×{auto.H}") : Loc.T(p.Key)))
            .ToList();
        var hit = items.FirstOrDefault(i => i.Value == value);
        if (hit == null)
        {
            hit = items.Last(); // 自定义
            var parts = value.Split('x');
            if (parts.Length == 2) { ResWidthBox.Text = parts[0]; ResHeightBox.Text = parts[1]; }
        }
        bool was = _loading;
        _loading = true;
        ResolutionBox.ItemsSource = items;
        ResolutionBox.SelectedItem = hit;
        _loading = was;
        UpdateCustomResPanel();
    }

    /// <summary>重新生成分辨率列表的文字（语言或屏幕变了），保持当前选择。</summary>
    private void RefreshResolutionNames()
    {
        var value = (ResolutionBox.SelectedItem as Item)?.Value ?? _settings.AirPlayResolution;
        if (value == "custom") value = $"{ResWidthBox.Text}x{ResHeightBox.Text}";
        FillResolutions(value);
    }

    private void UpdateCustomResPanel()
    {
        bool custom = SelectedProtocol() == CastProtocol.AirPlay && (ResolutionBox.SelectedItem as Item)?.Value == "custom";
        CustomResPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (custom && string.IsNullOrEmpty(ResWidthBox.Text)) { ResWidthBox.Text = "1920"; ResHeightBox.Text = "1080"; }
    }

    // ================= 裁剪 =================

    /// <summary>只列出实际裁掉的边，例如“下 10%”。</summary>
    private static string CropSummary(CropRect c) =>
        string.Join(" · ", new[] { (c.Top, "Main.EdgeTop"), (c.Bottom, "Main.EdgeBottom"), (c.Left, "Main.EdgeLeft"), (c.Right, "Main.EdgeRight") }
            .Where(e => e.Item1 >= 0.005)
            .Select(e => $"{Loc.T(e.Item2)} {Math.Round(e.Item1 * 100)}%"));

    /// <summary>横屏 / 竖屏两个下拉框：不裁剪、自定义（如果有）、各个预设。</summary>
    private void RefreshCropBoxes()
    {
        var source = SelectedProtocol() == CastProtocol.Dlna ? "dlna" : "airplay";
        var presets = CropStore.Presets();
        bool was = _loading;
        _loading = true;
        foreach (var box in new[] { CropLandBox, CropPortBox })
        {
            var key = $"{source}-{box.Tag}";
            var a = CropStore.GetAssignment(key);
            var items = new List<Item> { new("none", Loc.T("Main.CropNone")) };
            if (a is { Preset: null } && !a.Rect.IsEmpty) items.Add(new("custom", Loc.F("Main.CropCustom", CropSummary(a.Rect))));
            items.AddRange(presets.Select(p => new Item("preset:" + p.Name, p.Name)));
            box.ItemsSource = items;
            box.SelectedItem = a == null ? items[0]
                : a.Preset != null ? items.FirstOrDefault(i => string.Equals(i.Value, "preset:" + a.Preset, StringComparison.OrdinalIgnoreCase)) ?? items[0]
                : items.FirstOrDefault(i => i.Value == "custom") ?? items[0];
            box.ToolTip = a == null || a.Rect.IsEmpty ? null : CropSummary(CropStore.Get(key));
        }
        _loading = was;
    }

    /// <summary>选择裁剪：立即保存并应用到正在播放的窗口。</summary>
    private void OnCropChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || sender is not ComboBox { SelectedItem: Item choice } box) return;
        var key = $"{(SelectedProtocol() == CastProtocol.Dlna ? "dlna" : "airplay")}-{box.Tag}";
        if (choice.Value == "none") CropStore.SetCustom(key, CropRect.None);
        else if (choice.Value.StartsWith("preset:")) CropStore.UsePreset(key, choice.Value["preset:".Length..]);
        // "custom"：保持原来的自定义区域
    }

    // ================= 语言 =================

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageBox.SelectedItem is not Item item || item.Value == Loc.Current) return;
        Loc.Apply(item.Value);
        _settings.Language = item.Value;
        _settings.Save();
    }

    /// <summary>切换语言后，重新生成代码里拼出来的文字。</summary>
    private void OnLanguageApplied()
    {
        StatusText.Text = Loc.T(_statusKey);
        RunButton.Content = Loc.T(_running ? "Main.Stop" : "Main.Start");
        UpdateHowTo();
        FillScreens((ScreenBox.SelectedItem as Item)?.Value ?? Monitors.FollowMainWindow);
        RefreshResolutionNames();
        RefreshCropBoxes();
        RefreshEnvironmentInfo();
        if (ErrorText.Visibility == Visibility.Visible) ApplyFromUi();
    }

    // ================= 大字模式 =================

    private void OnLargeTextClick(object sender, RoutedEventArgs e)
    {
        var large = LargeTextButton.IsChecked == true;
        if (large == UiScale.Large) return;
        UiScale.Set(large);
        _settings.LargeText = large;
        _settings.Save();
    }

    // ================= 播放时隐藏 =================

    private void OnPlayerCountChanged(int count) => Dispatcher.BeginInvoke(() =>
    {
        if (count > 0 && _settings.HideWhilePlaying && IsVisible)
        {
            _hiddenForPlayback = true;
            Hide(); // 托盘图标、播放窗口的 ⚙ 按钮可以随时再打开
        }
        else if (count == 0 && _hiddenForPlayback)
        {
            _hiddenForPlayback = false;
            Show();
        }
    });

    /// <summary>显示设置窗口（托盘图标、播放窗口 ⚙ 按钮）。全屏播放窗口是置顶的，这里临时置顶以显示在它前面。</summary>
    public void ShowSettings()
    {
        _hiddenForPlayback = false; // 用户主动打开了，就不再自动隐藏 / 恢复
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Topmost = true;
        Activate();
    }

    // ================= 其它按钮 =================

    private void OnHelp(object sender, RoutedEventArgs e) => HelpWindow.ShowSingle(this);
    private void OnShowLog(object sender, RoutedEventArgs e) => LogWindow.ShowSingle(this);
    private void OnMiracastSettings(object sender, RoutedEventArgs e) => MiracastHelper.OpenProjectionSettings();
    private void OnMiracastInstall(object sender, RoutedEventArgs e) => MiracastHelper.OpenOptionalFeatures();

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        Topmost = false; // ShowSettings 里的临时置顶
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        ApplyFromUi(); // 正在编辑的文本框也保存
        _tray.Dispose();
        Loc.Changed -= OnLanguageApplied;
        StopAll();
        _player?.Dispose();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Application.Current.Shutdown(); // 关闭主窗口即退出（日志 / 帮助窗口一并关闭）
    }
}
