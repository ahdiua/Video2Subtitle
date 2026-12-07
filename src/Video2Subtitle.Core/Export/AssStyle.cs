using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Export;

public sealed record SecondaryStyle(int? FontSize, string Color, string OutlineColor, decimal OutlineWidth, decimal Spacing, string FontName);

public sealed record AssStyle(int FontSize, string PrimaryColor, string OutlineColor, decimal OutlineWidth,
    bool Bold, decimal Spacing, int MarginBottom, SecondaryStyle? Secondary, string FontName)
{
    public int SecondaryFontSize => Secondary?.FontSize ?? (int)(FontSize * .7m);
    internal SecondaryStyle SecondaryOrDefault => Secondary ?? new(null, "#ffffff", "#000000", 2m, .8m, FontName);

    public static AssStyle Load(string preset)
    {
        if (preset is not ("ass-anime" or "ass-default"))
            throw new ArgumentException(UiCulture.Format(Messages.UnknownSubtitleStyleSelectAssAnimeOrAss, preset));
        using var resource = typeof(AssStyle).Assembly.GetManifestResourceStream($"Video2Subtitle.Core.Export.Presets.{preset}.json")
            ?? throw new InvalidDataException(UiCulture.Format(Messages.BuiltInSubtitleStyleIsMissing, preset));
        return JsonSerializer.Deserialize(resource, ExportJson.Default.AssStyle)!;
    }

    public static string AssColor(string rgb)
    {
        if (rgb.Length != 7 || rgb[0] != '#' || !uint.TryParse(rgb.AsSpan(1), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out uint color)) throw new FormatException(UiCulture.Format(Messages.SubtitleColorsMustUseRRGGBB, rgb));
        return $"&H00{color & 255:X2}{(color >> 8) & 255:X2}{color >> 16:X2}";
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AssStyle))]
[JsonSerializable(typeof(ExportInputs))]
internal partial class ExportJson : JsonSerializerContext;
