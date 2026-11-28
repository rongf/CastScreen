using System.Windows;
using CastScreen.Core;
using CastScreen.Localization;

namespace CastScreen;

public partial class App : Application
{
    /// <summary>显示设置窗口（播放窗口的 ⚙ 按钮、托盘图标调用）。</summary>
    public static void ShowSettingsWindow() => (Current?.MainWindow as MainWindow)?.ShowSettings();

    private static Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 先判断是否已在运行：第二个实例只读取配置（用于提示语言），不写配置文件，避免和第一个实例同时写
        _singleInstance = new Mutex(true, @"Local\CastScreen.SingleInstance", out var created);

        // 加载语言（主窗口创建时就要用到文字资源）
        var settings = AppSettings.Load(writeBack: created);
        Loc.Apply(settings.Language);
        UiScale.Set(settings.LargeText);
        if (created) LogWindow.StartCollecting();

        if (!created)
        {
            MessageBox.Show(Loc.T("App.AlreadyRunning"), "CastScreen", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error($"未处理的异常：{ex.Exception}");
            MessageBox.Show(ex.Exception.Message, Loc.T("App.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Error($"致命错误：{ex.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Warn($"后台任务异常：{ex.Exception.InnerException?.Message}"); ex.SetObserved(); };
        base.OnStartup(e);
    }
}
