using System.Windows;
using System.Windows.Media;

namespace CastScreen.Core;

/// <summary>
/// 大字模式：把整个界面（文字、按钮、输入框）按比例放大，方便老年人使用。
/// 窗口调用 Attach 后，开关切换时自动放大 / 还原，窗口尺寸也跟着变。
/// </summary>
public static class UiScale
{
    public const double LargeFactor = 1.35;

    public static double Factor { get; private set; } = 1.0;
    public static bool Large => Factor > 1.0;

    public static event Action? Changed;

    public static void Set(bool large)
    {
        var f = large ? LargeFactor : 1.0;
        if (Math.Abs(f - Factor) < 0.001) return;
        Factor = f;
        Changed?.Invoke();
    }

    /// <summary>
    /// 放大窗口里的元素。targets 为空时放大窗口的全部内容并按比例改变窗口尺寸；
    /// 否则只放大指定元素（播放窗口：只放大控制条、提示等，不动视频）。
    /// </summary>
    public static void Attach(Window window, params FrameworkElement[] targets)
    {
        var whole = targets.Length == 0;
        var contentApplied = 1.0; // 内容已放大的倍数
        var sizeApplied = 1.0;    // 窗口尺寸已按多少倍放大（最大化 / 最小化时推迟到恢复正常大小后再调整）

        void ApplyContent()
        {
            var f = Factor;
            if (Math.Abs(f - contentApplied) < 0.001) return;
            FrameworkElement[] elements = !whole ? targets : window.Content is FrameworkElement c ? new[] { c } : Array.Empty<FrameworkElement>();
            foreach (var e in elements)
                e.LayoutTransform = Math.Abs(f - 1) < 0.001 ? Transform.Identity : new ScaleTransform(f, f);
            contentApplied = f;
        }

        void ApplySize()
        {
            if (!whole) return;
            var ratio = Factor / sizeApplied;
            if (Math.Abs(ratio - 1) < 0.001) return;
            // 最大化时改 Width / Height 不会影响恢复后的大小：等恢复成正常窗口再调整
            if (window.WindowState != WindowState.Normal) return;

            // 先记下原尺寸：提高 MinWidth 时 WPF 会同步改写 Width
            var w = window.Width * ratio;
            var h = window.Height * ratio;
            window.MinWidth *= ratio;
            window.MinHeight *= ratio;
            // 不超过窗口所在显示器的工作区（物理像素 → DIP）
            var monitor = Monitors.Resolve(Monitors.FollowMainWindow, window);
            var dpi = VisualTreeHelper.GetDpi(window);
            var maxW = monitor.WorkArea.Width / dpi.DpiScaleX;
            var maxH = monitor.WorkArea.Height / dpi.DpiScaleY;
            if (!double.IsNaN(w)) window.Width = Math.Min(w, maxW);
            if (!double.IsNaN(h)) window.Height = Math.Min(h, maxH);
            // 放大后不要跑出屏幕
            if (window.IsLoaded)
                window.Dispatcher.BeginInvoke(() => Monitors.KeepInside(window, monitor), System.Windows.Threading.DispatcherPriority.Loaded);
            sizeApplied = Factor;
        }

        void Apply()
        {
            ApplyContent();
            ApplySize();
        }

        void OnChanged() => window.Dispatcher.BeginInvoke(Apply);
        Apply();
        Changed += OnChanged;
        // 从最大化 / 最小化恢复后，补上推迟的尺寸调整
        window.StateChanged += (_, _) => window.Dispatcher.BeginInvoke(ApplySize, System.Windows.Threading.DispatcherPriority.Loaded);
        window.Closed += (_, _) => Changed -= OnChanged;
    }
}
