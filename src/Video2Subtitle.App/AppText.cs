using System.Globalization;
using Microsoft.Windows.ApplicationModel.Resources;

namespace Video2Subtitle.App;

internal static class AppText
{
    private static readonly ResourceLoader loader = new();
    internal static string Get(string key) => loader.GetString(key);
    internal static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentUICulture, Get(key), args);
}
