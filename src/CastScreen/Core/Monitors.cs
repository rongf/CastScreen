using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CastScreen.Core;

/// <summary>显示器信息（坐标为屏幕像素）。</summary>
public sealed record MonitorInfo(int Index, string DeviceName, bool Primary, Int32Rect Bounds, Int32Rect WorkArea);

/// <summary>枚举显示器、把窗口放到指定显示器上。</summary>
public static class Monitors
{
    /// <summary>配置值：跟随设置窗口所在的屏幕。</summary>
    public const string FollowMainWindow = "auto";

    public static List<MonitorInfo> All()
    {
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var info = Get(h);
            if (info != null) list.Add(info with { Index = list.Count + 1 });
            return true;
        }, IntPtr.Zero);
        // 主屏排第一，其余按从左到右
        return list.OrderByDescending(m => m.Primary).ThenBy(m => m.Bounds.X)
                   .Select((m, i) => m with { Index = i + 1 }).ToList();
    }

    /// <summary>根据配置（"auto" 或显示器设备名）找到目标显示器；找不到时退回设置窗口所在屏幕。</summary>
    public static MonitorInfo Resolve(string? setting, Window? reference)
    {
        var all = All();
        if (!string.IsNullOrEmpty(setting) && setting != FollowMainWindow)
        {
            var hit = all.FirstOrDefault(m => m.DeviceName == setting);
            if (hit != null) return hit;
        }
        if (reference != null)
        {
            var hwnd = new WindowInteropHelper(reference).Handle;
            if (hwnd != IntPtr.Zero && Get(MonitorFromWindow(hwnd, 2)) is { } m)
                return all.FirstOrDefault(x => x.DeviceName == m.DeviceName) ?? m;
        }
        return all.FirstOrDefault(m => m.Primary) ?? all[0];
    }

    /// <summary>把窗口（DIP 尺寸）居中放到指定显示器的工作区。窗口句柄需已创建。</summary>
    public static void CenterOn(Window window, MonitorInfo monitor, double widthDip, double heightDip)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var dpi = VisualTreeHelper.GetDpi(window);
        int w = (int)Math.Min(widthDip * dpi.DpiScaleX, monitor.WorkArea.Width);
        int h = (int)Math.Min(heightDip * dpi.DpiScaleY, monitor.WorkArea.Height);
        int x = monitor.WorkArea.X + (monitor.WorkArea.Width - w) / 2;
        int y = monitor.WorkArea.Y + (monitor.WorkArea.Height - h) / 2;
        SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0014 /* NOZORDER | NOACTIVATE */);
    }

    /// <summary>窗口超出所在显示器工作区时，把它挪回来（不改变大小）。</summary>
    public static void KeepInside(Window window, MonitorInfo monitor)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return;
        var a = monitor.WorkArea;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        int x = Math.Max(a.X, Math.Min(r.Left, a.X + a.Width - w));
        int y = Math.Max(a.Y, Math.Min(r.Top, a.Y + a.Height - h));
        if (x != r.Left || y != r.Top) SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0015 /* NOSIZE | NOZORDER | NOACTIVATE */);
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    private static MonitorInfo? Get(IntPtr hMonitor)
    {
        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfo(hMonitor, ref mi)) return null;
        return new MonitorInfo(0, mi.szDevice, (mi.dwFlags & 1) != 0, ToRect(mi.rcMonitor), ToRect(mi.rcWork));
    }

    private static Int32Rect ToRect(RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
