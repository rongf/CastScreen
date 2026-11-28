using System.Globalization;
using System.Windows;

namespace CastScreen.Localization;

/// <summary>
/// 界面多语言。文字放在 Strings.&lt;语言&gt;.xaml 资源字典里，XAML 用 {DynamicResource 键}，
/// 代码用 Loc.T("键")。切换语言时替换资源字典，界面立即更新。
/// </summary>
public static class Loc
{
    /// <summary>支持的语言（代码对应 Strings.&lt;代码&gt;.xaml），名称用该语言自己的写法。</summary>
    public static readonly (string Code, string Name)[] Languages =
    [
        // 按各语言自己的名称排序：先拉丁字母，再西里尔字母，再中日韩
        ("de", "Deutsch"), ("en", "English"), ("es", "Español"), ("fr", "Français"), ("pt", "Português"),
        ("ru", "Русский"), ("ja", "日本語"), ("zh-CN", "简体中文"), ("zh-TW", "繁體中文"), ("ko", "한국어"),
    ];

    private static ResourceDictionary? _current;

    public static string Current { get; private set; } = "zh-CN";

    /// <summary>语言切换后触发（代码里生成的文字需要重新生成）。</summary>
    public static event Action? Changed;

    /// <summary>
    /// 没有保存过语言时：严格按 Windows“首选语言”列表的第一个（列表读不到时用系统界面语言），
    /// 映射到支持的语言；不支持的语言用英文。
    /// </summary>
    public static string DefaultLanguage()
    {
        var first = PreferredLanguages().FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? CultureInfo.CurrentUICulture.Name;
        return Map(first);
    }

    /// <summary>把语言标签（如 zh-Hans-CN、zh-TW、pt-PT、de-AT）映射到支持的语言代码。</summary>
    public static string Map(string tag)
    {
        tag = tag.Trim().ToLowerInvariant();
        if (tag.StartsWith("zh"))
            return tag.Contains("hant") || tag.EndsWith("-tw") || tag.EndsWith("-hk") || tag.EndsWith("-mo") ? "zh-TW" : "zh-CN";
        var primary = tag.Split('-')[0];
        return Languages.Any(l => l.Code == primary) ? primary : "en";
    }

    /// <summary>Windows 设置里的“首选语言”列表（包括没装显示语言包的语言）。</summary>
    private static IEnumerable<string> PreferredLanguages()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\International\User Profile");
            return key?.GetValue("Languages") as string[] ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void Apply(string? code)
    {
        if (code == null || !Languages.Any(l => l.Code == code)) code = DefaultLanguage();
        var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Localization/Strings.{code}.xaml") };
        var merged = Application.Current.Resources.MergedDictionaries;
        if (_current != null) merged.Remove(_current);
        merged.Add(dict);
        _current = dict;
        Current = code;
        Changed?.Invoke();
    }

    public static string T(string key) => Application.Current?.TryFindResource(key) as string ?? key;

    public static string F(string key, params object?[] args) => string.Format(T(key), args);
}
