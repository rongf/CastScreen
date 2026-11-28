using System.Diagnostics;
using System.Text;
using System.Windows;
using CastScreen.Core;

namespace CastScreen;

/// <summary>运行日志窗口。日志在后台一直收集，打开窗口时显示最近的内容。</summary>
public partial class LogWindow : Window
{
    private const int MaxLines = 2000;
    private static readonly LinkedList<string> Buffer = new();
    private static readonly object Gate = new();
    private static LogWindow? _instance;

    /// <summary>程序启动时调用一次，开始收集日志。</summary>
    public static void StartCollecting()
    {
        Log.Message += line =>
        {
            lock (Gate)
            {
                Buffer.AddLast(line);
                while (Buffer.Count > MaxLines) Buffer.RemoveFirst();
            }
            _instance?.Dispatcher.BeginInvoke(() => _instance?.Append(line));
        };
    }

    public static void ShowSingle(Window owner)
    {
        if (_instance == null)
        {
            _instance = new LogWindow { Owner = owner };
            Core.UiScale.Attach(_instance);
            _instance.Closed += (_, _) => _instance = null;
            _instance.Show();
        }
        else
        {
            if (_instance.WindowState == WindowState.Minimized) _instance.WindowState = WindowState.Normal;
            _instance.Activate();
        }
    }

    private LogWindow()
    {
        InitializeComponent();
        var sb = new StringBuilder();
        lock (Gate) foreach (var l in Buffer) sb.AppendLine(l);
        LogBox.Text = sb.ToString();
        Loaded += (_, _) => LogBox.ScrollToEnd();
    }

    private void Append(string line)
    {
        if (LogBox.LineCount > MaxLines) LogBox.Clear();
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        lock (Gate) Buffer.Clear();
        LogBox.Clear();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", AppSettings.Folder) { UseShellExecute = true });
}
