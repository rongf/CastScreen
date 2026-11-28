using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CastScreen.Core;

/// <summary>投屏方式：同一时间只运行一种。</summary>
public enum CastProtocol
{
    AirPlay,
    Dlna,
    Miracast
}

public enum DisplayMode
{
    Window,
    Fullscreen
}

/// <summary>用户配置，保存在 %AppData%\CastScreen\settings.json。</summary>
public sealed class AppSettings
{
    // ---- 基本 ----
    public string DeviceName { get; set; } = "CastScreen-" + Environment.MachineName;
    public bool AutoStartReceivers { get; set; } = true;
    /// <summary>当前使用的投屏方式（只运行这一种）。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CastProtocol Protocol { get; set; } = CastProtocol.AirPlay;
    /// <summary>界面语言：zh-CN / en；为空时跟随系统。</summary>
    public string? Language { get; set; }
    /// <summary>大字模式：界面整体放大。</summary>
    public bool LargeText { get; set; }

    // ---- 显示 ----
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DisplayMode DisplayMode { get; set; } = DisplayMode.Window;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 720;
    public bool AlwaysOnTop { get; set; }
    /// <summary>开始播放时自动隐藏设置窗口，播放结束后恢复（隐藏时可从托盘图标打开）。</summary>
    public bool HideWhilePlaying { get; set; } = true;
    /// <summary>播放窗口所在屏幕："auto" 跟随设置窗口，或显示器设备名（如 DISPLAY2 的设备名）。</summary>
    public string PlayerScreen { get; set; } = Monitors.FollowMainWindow;

    // ---- AirPlay ----
    /// <summary>AirPlay 的 Ed25519 身份种子（固定下来，iPhone 才会认为是同一台设备）。</summary>
    public string AirPlayKeySeed { get; set; } = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    /// <summary>AirPlay 的设备 ID（MAC 地址格式，本地管理地址）。</summary>
    public string AirPlayDeviceId { get; set; } = NewDeviceId();
    public string AirPlayResolution { get; set; } = "1920x1080";
    public int AirPlayFps { get; set; } = 60;

    // ---- DLNA ----
    public int DlnaPort { get; set; } = 49152;
    public string DlnaUuid { get; set; } = Guid.NewGuid().ToString();

    private static string NewDeviceId()
    {
        var b = System.Security.Cryptography.RandomNumberGenerator.GetBytes(6);
        b[0] = (byte)((b[0] & 0xFC) | 0x02); // 本地管理、单播
        return string.Join(":", b.Select(x => x.ToString("X2")));
    }

    // ---- 持久化 ----
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CastScreen");

    public static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly object FileLock = new();

    /// <summary>
    /// 读取配置。writeBack：把读到的配置立即写回（旧配置缺少的新字段，如随机生成的身份，就固定下来）。
    /// 文件暂时被占用会重试；内容损坏时先备份坏文件再用默认配置，不会悄悄覆盖掉用户的配置。
    /// </summary>
    public static AppSettings Load(bool writeBack = true)
    {
        AppSettings? s = null;
        if (File.Exists(FilePath))
        {
            for (int attempt = 1; s == null; attempt++)
            {
                try
                {
                    string text;
                    lock (FileLock) text = File.ReadAllText(FilePath);
                    s = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
                    if (s == null) throw new JsonException("空配置");
                }
                catch (IOException ex) when (attempt < 10)
                {
                    Thread.Sleep(100); // 可能正被杀毒 / 同步软件或另一个实例占用
                    _ = ex;
                }
                catch (Exception ex)
                {
                    Log.Warn($"读取配置失败，使用默认配置：{ex.Message}");
                    if (ex is JsonException) Backup();
                    break;
                }
            }
        }
        s ??= new AppSettings();
        if (writeBack)
        {
            try { s.Save(); }
            catch (Exception ex) { Log.Warn($"保存配置失败：{ex.Message}"); } // 写不回去也照常使用读到的配置
        }
        return s;
    }

    /// <summary>保存损坏的配置文件副本（settings.json.bad-时间），方便找回。</summary>
    private static void Backup()
    {
        try { File.Copy(FilePath, $"{FilePath}.bad-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true); }
        catch { }
    }

    /// <summary>原子写入：先写临时文件再替换，写到一半中断（断电、崩溃）也不会留下半截文件。</summary>
    public void Save()
    {
        var json = JsonSerializer.Serialize(this, JsonOptions);
        lock (FileLock)
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
    }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
}
