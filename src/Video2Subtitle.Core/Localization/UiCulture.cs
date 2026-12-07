using System.Globalization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Localization;

public static class UiCulture
{
    public static string Resolve(InterfaceLanguage choice, string systemLanguage, string? languageOverride = null) =>
        languageOverride is "zh-CN" or "en-US" ? languageOverride : choice switch
        {
            InterfaceLanguage.SimplifiedChinese => "zh-CN",
            InterfaceLanguage.English => "en-US",
            _ => systemLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en-US"
        };

    public static void Set(string language)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    internal static string Format(string format, params object?[] args) =>
        string.Format(CultureInfo.CurrentUICulture, format, args);
}
