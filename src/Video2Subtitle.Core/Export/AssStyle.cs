using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Export;

public sealed record SecondaryStyle(int? FontSize, string Color, string OutlineColor, decimal OutlineWidth, decimal Spacing, string FontName)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? FontFallbacks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Bold { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ScaleX { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Shadow { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? OutlineOpacity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BackOpacity { get; init; }
}

public sealed record AssFontUsage(IReadOnlyList<string> FontChain, string UsedFont, bool PreferredInstalled, bool UsedInstalled)
{
    public string PreferredFont => FontChain[0];
    public bool PreferredIsVariable { get; init; }
}

public sealed record AssStyle(int FontSize, string PrimaryColor, string OutlineColor, decimal OutlineWidth,
    bool Bold, decimal Spacing, int MarginBottom, SecondaryStyle? Secondary, string FontName)
{
    internal const string DefaultJapaneseFont = "Noto Sans JP";
    public static ImmutableArray<string> PresetIds { get; } =
        ["ass-anime", "ass-default", "ass-sans", "ass-serif", "ass-shadow", "ass-box"];

    private static readonly Lazy<FrozenSet<string>> presetFontNames = new(() => PresetIds.Select(Load)
        .SelectMany(style => FontChain(style.FontName, style.FontFallbacks).Concat(style.SecondaryChain()).Concat(style.JapaneseChain()))
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    internal static IReadOnlySet<string> PresetFontNames => presetFontNames.Value;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? FontFallbacks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? JapaneseFonts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ScaleX { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Shadow { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? OutlineOpacity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BackOpacity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Box { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JapaneseFont { get; internal init; }

    public int SecondaryFontSize => Secondary?.FontSize ?? (int)(FontSize * .7m);
    internal SecondaryStyle SecondaryOrDefault => Secondary ?? new(null, "#ffffff", "#000000", 2m, .8m, FontName);

    public static AssStyle Load(string preset)
    {
        if (!PresetIds.Contains(preset))
            throw new ArgumentException(UiCulture.Format(Messages.UnknownSubtitleStyleSelectAssAnimeOrAss, preset, string.Join(", ", PresetIds)));
        using var resource = typeof(AssStyle).Assembly.GetManifestResourceStream($"Video2Subtitle.Core.Export.Presets.{preset}.json")
            ?? throw new InvalidDataException(UiCulture.Format(Messages.BuiltInSubtitleStyleIsMissing, preset));
        return JsonSerializer.Deserialize(resource, ExportJson.Default.AssStyle)!;
    }

    public static IReadOnlyList<AssFontUsage> DescribeFonts(string preset, SubtitleLayout layout, string sourceLanguage, string targetLanguage) =>
        DescribeFonts(preset, layout, sourceLanguage, targetLanguage, InstalledFontCatalog.SystemFonts());

    internal static IReadOnlyList<AssFontUsage> DescribeFonts(string preset, SubtitleLayout layout, string sourceLanguage,
        string targetLanguage, InstalledFontCatalog catalog) =>
        Load(preset).DescribeFonts(layout, IsJapaneseLanguage(sourceLanguage) || sourceLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase),
            IsJapaneseLanguage(targetLanguage), catalog);

    internal IReadOnlyList<AssFontUsage> DescribeFonts(SubtitleLayout layout, bool japaneseSource, bool japaneseTarget, InstalledFontCatalog catalog)
    {
        var fonts = new List<AssFontUsage>(2);
        switch (layout)
        {
            case SubtitleLayout.TranslationAbove: Add(japaneseTarget, false); Add(japaneseSource, true); break;
            case SubtitleLayout.SourceAbove: Add(japaneseSource, false); Add(japaneseTarget, true); break;
            case SubtitleLayout.TranslationOnly: Add(japaneseTarget, false); break;
            case SubtitleLayout.SourceOnly: Add(japaneseSource, false); break;
            default: throw new ArgumentException(Messages.UnknownSubtitleLayout);
        }
        return fonts;

        void Add(bool japanese, bool secondary)
        {
            var chain = japanese ? JapaneseChain() : secondary ? SecondaryChain() : FontChain(FontName, FontFallbacks);
            if (fonts.Any(f => f.FontChain.SequenceEqual(chain, StringComparer.OrdinalIgnoreCase))) return;
            string used = SelectFont(chain, catalog);
            fonts.Add(new(chain, used, catalog.IsInstalled(chain[0]), catalog.IsInstalled(used))
                { PreferredIsVariable = catalog.IsVariable(chain[0]) });
        }
    }

    internal AssStyle ResolveFonts(InstalledFontCatalog? catalog)
    {
        if (FontFallbacks == null && Secondary?.FontFallbacks == null && JapaneseFonts == null) return this;
        catalog ??= InstalledFontCatalog.SystemFonts();
        return this with
        {
            FontName = SelectFont(FontChain(FontName, FontFallbacks), catalog),
            Secondary = Secondary is { } line ? line with { FontName = SelectFont(SecondaryChain(), catalog) } : null,
            JapaneseFont = JapaneseFonts is { Length: > 0 } ? SelectFont(JapaneseFonts, catalog) : null
        };
    }

    internal static bool IsJapaneseLanguage(string language) =>
        language.Split('-', 2)[0].Equals("ja", StringComparison.OrdinalIgnoreCase);

    private string[] JapaneseChain() => JapaneseFonts is { Length: > 0 } ? JapaneseFonts : [DefaultJapaneseFont];

    private string[] SecondaryChain() =>
        Secondary is { } line ? FontChain(line.FontName, line.FontFallbacks) : FontChain(FontName, FontFallbacks);

    private static string[] FontChain(string preferred, string[]? fallbacks) => [preferred, .. fallbacks ?? []];

    private static string SelectFont(string[] chain, InstalledFontCatalog catalog) =>
        chain.FirstOrDefault(catalog.IsInstalled) ?? chain[0];

    public static string AssColor(string rgb) => AssColor(rgb, 1);

    internal static string AssColor(string rgb, decimal opacity)
    {
        if (rgb.Length != 7 || rgb[0] != '#' || !uint.TryParse(rgb.AsSpan(1), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out uint color)) throw new FormatException(UiCulture.Format(Messages.SubtitleColorsMustUseRRGGBB, rgb));
        if (opacity is < 0 or > 1) throw new FormatException(UiCulture.Format(Messages.ValueOutOfRange, 0, 1, nameof(opacity)));
        int alpha = (int)Math.Round((1 - opacity) * 255, MidpointRounding.AwayFromZero);
        return $"&H{alpha:X2}{color & 255:X2}{(color >> 8) & 255:X2}{color >> 16:X2}";
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AssStyle))]
[JsonSerializable(typeof(ExportInputs))]
internal partial class ExportJson : JsonSerializerContext;
