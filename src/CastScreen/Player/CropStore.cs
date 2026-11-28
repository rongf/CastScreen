using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CastScreen.Core;

namespace CastScreen.Player;

/// <summary>裁剪区域：四边各裁掉画面的比例（0 ~ 1）。</summary>
public sealed record CropRect(double Left, double Top, double Right, double Bottom)
{
    public static readonly CropRect None = new(0, 0, 0, 0);

    [JsonIgnore]
    public bool IsEmpty => Left <= 0.001 && Top <= 0.001 && Right <= 0.001 && Bottom <= 0.001;
}

/// <summary>某个来源 + 方向使用的裁剪：引用一个命名预设，或者一个未命名的自定义区域。</summary>
public sealed record CropAssignment(string? Preset, CropRect Rect);

/// <summary>
/// 裁剪设置（%AppData%\CastScreen\crop.json）：
///   Presets：命名的裁剪预设（如 "hg-1"），可以在不同来源间复用；
///   Assignments：每个来源（airplay / dlna）+ 方向（横 / 竖）当前使用哪个预设或自定义区域。
/// 修改预设后，所有引用它的地方都跟着变。
/// </summary>
public static class CropStore
{
    private sealed class Data
    {
        public Dictionary<string, CropRect> Presets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CropAssignment> Assignments { get; set; } = new();
        /// <summary>裁剪时选框锁定为显示区域（窗口 / 屏幕）的长宽比。</summary>
        public bool LockToDisplay { get; set; } = true;
    }

    private static readonly object Gate = new();
    private static Data? _data;

    /// <summary>裁剪设置有变化（参数为受影响的键，"*" 表示可能影响全部）。可能在任意线程触发。</summary>
    public static event Action<string>? Changed;

    /// <summary>设置界面里列出的四种组合。</summary>
    public static readonly string[] AllKeys = ["airplay-landscape", "airplay-portrait", "dlna-landscape", "dlna-portrait"];

    private static string FilePath => Path.Combine(AppSettings.Folder, "crop.json");

    public static string Key(string source, uint width, uint height) =>
        $"{source}-{(width >= height ? "landscape" : "portrait")}";

    // ================= 读取 =================

    /// <summary>某个来源实际生效的裁剪区域。</summary>
    public static CropRect Get(string key)
    {
        lock (Gate)
        {
            var d = Load();
            if (!d.Assignments.TryGetValue(key, out var a)) return CropRect.None;
            if (a.Preset != null && d.Presets.TryGetValue(a.Preset, out var p)) return p;
            return a.Rect;
        }
    }

    public static CropAssignment? GetAssignment(string key)
    {
        lock (Gate) return Load().Assignments.GetValueOrDefault(key);
    }

    /// <summary>所有预设（按名称排序）。</summary>
    public static List<(string Name, CropRect Rect)> Presets()
    {
        lock (Gate) return Load().Presets.OrderBy(p => p.Key, StringComparer.CurrentCultureIgnoreCase).Select(p => (p.Key, p.Value)).ToList();
    }

    public static bool LockToDisplay
    {
        get { lock (Gate) return Load().LockToDisplay; }
        set
        {
            lock (Gate)
            {
                var d = Load();
                if (d.LockToDisplay == value) return;
                d.LockToDisplay = value;
                Save(d);
            }
        }
    }

    // ================= 修改 =================

    /// <summary>使用未命名的自定义区域（空区域 = 不裁剪）。</summary>
    public static void SetCustom(string key, CropRect rect)
    {
        lock (Gate)
        {
            var d = Load();
            if (rect.IsEmpty) d.Assignments.Remove(key);
            else d.Assignments[key] = new CropAssignment(null, rect);
            Save(d);
        }
        Changed?.Invoke(key);
    }

    /// <summary>使用某个预设。</summary>
    public static void UsePreset(string key, string name)
    {
        lock (Gate)
        {
            var d = Load();
            if (!d.Presets.TryGetValue(name, out var rect)) return;
            d.Assignments[key] = new CropAssignment(name, rect);
            Save(d);
        }
        Changed?.Invoke(key);
    }

    /// <summary>保存（或覆盖）一个预设，并让 key 使用它。</summary>
    public static void SavePresetAndUse(string key, string name, CropRect rect)
    {
        lock (Gate)
        {
            var d = Load();
            // 名称不区分大小写：已有“HG-1”时保存“hg-1”就是覆盖它，引用也用已有的写法（否则设置界面对不上）
            name = d.Presets.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;
            d.Presets[name] = rect;
            d.Assignments[key] = new CropAssignment(name, rect);
            Save(d);
        }
        Changed?.Invoke("*"); // 覆盖预设会影响所有引用它的地方
    }

    /// <summary>删除预设。正在使用它的地方改为同样区域的自定义裁剪（画面不会突然变化）。</summary>
    public static void DeletePreset(string name)
    {
        lock (Gate)
        {
            var d = Load();
            if (!d.Presets.Remove(name, out var rect)) return;
            foreach (var k in d.Assignments.Where(a => string.Equals(a.Value.Preset, name, StringComparison.OrdinalIgnoreCase)).Select(a => a.Key).ToList())
            {
                if (rect.IsEmpty) d.Assignments.Remove(k); // 空预设：直接变成不裁剪
                else d.Assignments[k] = new CropAssignment(null, rect);
            }
            Save(d);
        }
        Changed?.Invoke("*");
    }

    // ================= 持久化 =================

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static Data Load()
    {
        if (_data != null) return _data;
        try
        {
            if (File.Exists(FilePath))
            {
                var text = File.ReadAllText(FilePath);
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("Presets", out _) || doc.RootElement.TryGetProperty("Assignments", out _))
                {
                    _data = JsonSerializer.Deserialize<Data>(text, JsonOptions);
                    if (_data != null)
                        _data.Presets = new Dictionary<string, CropRect>(_data.Presets, StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    // 旧格式：{ 键: 区域 } → 转成自定义裁剪
                    var old = JsonSerializer.Deserialize<Dictionary<string, CropRect>>(text) ?? [];
                    _data = new Data();
                    foreach (var (k, r) in old) _data.Assignments[k] = new CropAssignment(null, r);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取裁剪设置失败：{ex.Message}");
        }
        return _data ??= new Data();
    }

    private static void Save(Data d)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            // 先写临时文件再替换，写到一半中断也不会留下半截文件
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d, JsonOptions));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"保存裁剪设置失败：{ex.Message}");
        }
    }
}
