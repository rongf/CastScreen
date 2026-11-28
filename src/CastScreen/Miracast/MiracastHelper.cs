using System.Diagnostics;
using System.IO;
using CastScreen.Core;

namespace CastScreen.Miracast;

/// <summary>
/// Miracast（Windows 电脑 Win+K、安卓"无线投屏/屏幕镜像"）。
/// Miracast 依赖 Wi-Fi Direct 驱动栈，只能使用 Windows 自带的接收端"无线显示器"应用：
/// 只有它打开时，这台电脑才能被搜到，投过来的画面也显示在它的窗口里。
/// 这里负责打开 / 关闭它，并引导安装该可选功能。
/// </summary>
public static class MiracastHelper
{
    private const string PackageFolder = "Microsoft.PPIProjection_cw5n1h2txyewy";
    private const string AppId = PackageFolder + "!Microsoft.PPIProjection";

    public static bool IsInstalled =>
        Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps", PackageFolder));

    /// <summary>接收端进程（Receiver.exe）是否在运行。</summary>
    public static bool IsReceiverRunning => ReceiverProcesses().Any();

    /// <summary>打开系统"无线显示器"接收端。它自带全屏（窗口内双击或 Win+Shift+Enter）。</summary>
    public static void LaunchReceiver() =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{AppId}") { UseShellExecute = true });

    /// <summary>关闭接收端（切换到其它投屏方式、停止、退出程序时）。</summary>
    public static void CloseReceiver()
    {
        foreach (var p in ReceiverProcesses())
        {
            try
            {
                p.Kill();
                Log.Info("已关闭系统“无线显示器”");
            }
            catch (Exception ex)
            {
                Log.Warn($"关闭“无线显示器”失败：{ex.Message}");
            }
            finally
            {
                p.Dispose();
            }
        }
    }

    private static IEnumerable<Process> ReceiverProcesses()
    {
        foreach (var p in Process.GetProcessesByName("Receiver"))
        {
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (path != null && path.Contains(PackageFolder, StringComparison.OrdinalIgnoreCase)) yield return p;
            else p.Dispose();
        }
    }

    /// <summary>打开"投影到此电脑"设置页（可设置允许投屏、是否需要 PIN）。</summary>
    public static void OpenProjectionSettings() =>
        Process.Start(new ProcessStartInfo("ms-settings:project") { UseShellExecute = true });

    /// <summary>打开"可选功能"页，用于安装"无线显示器"。</summary>
    public static void OpenOptionalFeatures() =>
        Process.Start(new ProcessStartInfo("ms-settings:optionalfeatures") { UseShellExecute = true });
}
