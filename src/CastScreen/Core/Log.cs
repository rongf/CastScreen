using System.IO;

namespace CastScreen.Core;

/// <summary>简单的全局日志：写文件，并通过事件推送到界面。</summary>
public static class Log
{
    private static readonly object Gate = new();
    public static event Action<string>? Message;

    public static string FilePath => Path.Combine(AppSettings.Folder, "castscreen.log");

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERROR", msg);

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss} [{level}] {msg}";
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.Folder);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch
            {
                // 日志写失败不影响主流程
            }
        }
        Message?.Invoke(line);
    }
}
