using System.Security.Cryptography;
using System.Text;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class AssStyleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void PresetListMatchesEmbeddedResources()
    {
        string[] expected = ["ass-anime", "ass-default", "ass-sans", "ass-serif", "ass-shadow", "ass-box"];
        Assert.Equal(expected, AssStyle.PresetIds);
        const string prefix = "Video2Subtitle.Core.Export.Presets.";
        var resources = typeof(AssStyle).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
            .Select(name => name[prefix.Length..^5]);
        Assert.Equal(expected.Order(), resources.Order());
        Assert.All(expected, preset => Assert.True(AssStyle.Load(preset).FontSize > 0));
        string message = Assert.Throws<ArgumentException>(() => AssStyle.Load("missing")).Message;
        Assert.Contains(string.Join(", ", expected), message);
    }

    [Theory]
    [InlineData("ass-anime", "c5e26268f40cfed9d8d2e8fce991329b0c4de6c2bdae3b28777cb533955ca706",
        "ae78a2231b47c094d1ba4cf2b1fb6bdbb1bee241c6cfad88b04a9005682fcc4e",
        "4c5020313368cf3f8e76aa2ef92bc46c7bd2531f04621e855cf7971ae440c878")]
    [InlineData("ass-default", "f28aabd251a4786289d42d19b5de91e7f41decd7967686e882b6516e7ef019d9",
        "571c77a2d5a87f297124cbc1c50406411d9199bbb77a7851bf90bd1888271b90",
        "ae66fbc9490b5bd046c120230f6e763a4afc1d72b1173e7abca7854977f708a7")]
    public void LegacyPresetMatchesHead(string preset, string inputsHash, string lfHash, string crlfHash)
    {
        var cues = new Cue[] { new() { Id = 1, Source = "おはよう", Translation = "早上好", StartMs = 1234, EndMs = 5678 } };
        var media = new MediaInfo { Width = 1280, Height = 960 };
        var project = new Project { Id = "legacy", VideoPath = Path.GetFullPath("sample.mkv"), Media = media,
            Options = new() { SourceLanguage = "auto", TargetLanguage = "zh" } };
        var input = ProjectExport.Inputs(project, new(), new(SubtitleLayout.TranslationAbove, preset), ProjectExport.CuesHash(cues))
            with { Paths = ["sample.ass"] };
        string ass = AssWriter.Write(cues, media, input.Layout, input.Style, input.TranslationLimit, input.SourceLanguage,
            input.TargetLanguage, Ct);
        Assert.Equal(inputsHash, ProjectExport.InputHash(input));
        Assert.Equal(OperatingSystem.IsWindows() ? crlfHash : lfHash,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ass))));
    }

    [Theory]
    [InlineData("ass-box", "Default", "&H59000000", "&H00000000", "0", "100", "3", "8", "0")]
    [InlineData("ass-box", "Secondary", "&H59000000", "&H00000000", "0", "100", "3", "8", "0")]
    [InlineData("ass-shadow", "Default", "&H00000000", "&H66000000", "0", "100", "1", "1.5", "2.5")]
    [InlineData("ass-shadow", "Secondary", "&H00000000", "&H66000000", "0", "100", "1", "1.2", "2")]
    [InlineData("ass-serif", "Default", "&H00000000", "&H00000000", "-1", "95", "1", "3.3", "0")]
    [InlineData("ass-serif", "Secondary", "&H00000000", "&H00000000", "0", "100", "1", "3", "0")]
    public void BuiltInStylesWriteAssFields(string preset, string name, string outline, string back,
        string bold, string scale, string border, string outlineWidth, string shadow)
    {
        var fields = StyleLine(Write(AssStyle.Load(preset)), name);
        Assert.Equal(new[] { outline, back, bold }, fields[5..8]);
        Assert.Equal(scale, fields[11]);
        Assert.Equal(new[] { border, outlineWidth, shadow }, fields[15..18]);
    }

    [Fact]
    public void SecondaryCanOverrideColorsAndOpacityOrInheritEachField()
    {
        var style = AssStyle.Load("ass-serif") with
        {
            ScaleX = 82.5m, Shadow = 3, OutlineOpacity = .5m, BackColor = "#abcdef", BackOpacity = .5m
        };
        var line = style.Secondary! with { BackColor = "#123456", BackOpacity = .7m, OutlineOpacity = 0,
            Bold = null, ScaleX = null };
        var fields = StyleLine(Write(style with { Secondary = line }), "Secondary");
        Assert.Equal(new[] { "&HFF000000", "&H4D563412", "-1" }, fields[5..8]);
        Assert.Equal("82.5", fields[11]);
        Assert.Equal("3", fields[17]);
        Assert.Equal("&H80EFCDAB", StyleLine(Write(style), "Default")[6]);
    }

    [Fact]
    public void RejectsInvalidColorsAndOpacities()
    {
        Assert.Contains("#RRGGBB", Assert.Throws<FormatException>(() => Write(AssStyle.Load("ass-box") with { BackColor = "#xyz" })).Message);
        Assert.Throws<FormatException>(() => Write(AssStyle.Load("ass-box") with { OutlineOpacity = -0.01m }));
        Assert.Throws<FormatException>(() => Write(AssStyle.Load("ass-box") with { BackOpacity = 1.01m }));
    }

    [Fact]
    public void ResolvesFirstInstalledNamesCaseInsensitivelyAndKeepsPreferredWhenUnavailable()
    {
        var style = AssStyle.Load("ass-sans");
        var secondary = Assert.IsType<SecondaryStyle>(style.Secondary);
        var catalog = new InstalledFontCatalog(["noto sans cjk sc medium", "microsoft yahei", "noto sans cjk jp medium", "Yu Gothic Medium"]);
        var resolved = style.ResolveFonts(catalog);
        Assert.Equal("Noto Sans CJK SC Medium", resolved.FontName);
        Assert.Equal("Noto Sans CJK SC Medium", resolved.Secondary!.FontName);
        Assert.Equal("Noto Sans CJK JP Medium", resolved.JapaneseFont);
        Assert.Equal(style.FontName, style.ResolveFonts(new([style.FontName.ToLowerInvariant(), "Microsoft YaHei"])).FontName);
        foreach (var missing in new InstalledFontCatalog[] { new([]), new(null) })
        {
            var unchanged = style.ResolveFonts(missing);
            Assert.Equal(style.FontName, unchanged.FontName);
            Assert.Equal(secondary.FontName, unchanged.Secondary!.FontName);
            Assert.Equal(style.JapaneseFonts![0], unchanged.JapaneseFont);
        }
    }

    [Fact]
    public void WriterUsesResolvedJapanesePrimaryAndSecondaryFontsByLanguageAndPosition()
    {
        var style = AssStyle.Load("ass-sans");
        style = style with { Secondary = style.Secondary! with { FontFallbacks = ["Secondary fallback"] } };
        var catalog = new InstalledFontCatalog(["Microsoft YaHei", "Secondary fallback", "Yu Gothic Medium"]);
        var resolved = style.ResolveFonts(catalog);
        Assert.Equal("Microsoft YaHei", StyleLine(Write(resolved), "Default")[1]);
        Assert.Equal("Secondary fallback", StyleLine(Write(resolved), "Secondary")[1]);
        var cues = new Cue[] { new() { Id = 1, Source = "原文", SourceFix = "おはよう", Translation = "你好", EndMs = 1000 } };
        string japaneseAbove = AssWriter.Write(cues, new(), SubtitleLayout.SourceAbove, resolved, 20, "auto", "zh", Ct);
        Assert.Equal("Yu Gothic Medium", StyleLine(japaneseAbove, "Default")[1]);
        Assert.Equal("Secondary fallback", StyleLine(japaneseAbove, "Secondary")[1]);
        string japaneseBelow = AssWriter.Write(cues, new(), SubtitleLayout.TranslationAbove, resolved, 20, "JA-JP", "zh", Ct);
        Assert.Equal("Microsoft YaHei", StyleLine(japaneseBelow, "Default")[1]);
        Assert.Equal("Yu Gothic Medium", StyleLine(japaneseBelow, "Secondary")[1]);
    }

    [Fact]
    public void DescribesVisibleFontChainsAndTreatsAutoSourceAsJapanese()
    {
        var catalog = new InstalledFontCatalog(["Microsoft YaHei", "Yu Gothic Medium"]);
        IReadOnlyList<AssFontUsage> Fonts(SubtitleLayout layout, string source, string target) =>
            AssStyle.DescribeFonts("ass-sans", layout, source, target, catalog);

        var target = Assert.Single(Fonts(SubtitleLayout.TranslationOnly, "auto", "zh"));
        Assert.Equal("FZLanTingHei-DB-GBK", target.PreferredFont);
        Assert.Equal("Microsoft YaHei", target.UsedFont);
        Assert.False(target.PreferredInstalled);
        Assert.True(target.UsedInstalled);
        var source = Assert.Single(Fonts(SubtitleLayout.SourceOnly, "AUTO", "zh"));
        Assert.Equal("FOT-UDKakugo_Large Pr6N B", source.PreferredFont);
        Assert.Equal("Yu Gothic Medium", source.UsedFont);
        Assert.False(source.PreferredInstalled);
        Assert.True(source.UsedInstalled);
        Assert.Equal(new[] { target.UsedFont, source.UsedFont },
            Fonts(SubtitleLayout.TranslationAbove, "auto", "zh").Select(f => f.UsedFont));
        Assert.Equal(new[] { source.UsedFont, target.UsedFont },
            Fonts(SubtitleLayout.SourceAbove, "ja-JP", "zh").Select(f => f.UsedFont));
        Assert.Equal(source.UsedFont, Assert.Single(Fonts(SubtitleLayout.TranslationOnly, "en", "ja-JP")).UsedFont);
        Assert.Single(Fonts(SubtitleLayout.SourceAbove, "en", "zh"));
        Assert.Single(Fonts(SubtitleLayout.TranslationAbove, "ja", "ja"));

        var unknown = Assert.Single(AssStyle.DescribeFonts("ass-sans", SubtitleLayout.SourceOnly, "auto", "zh", new(null)));
        Assert.Equal(unknown.PreferredFont, unknown.UsedFont);
        Assert.False(unknown.PreferredInstalled);
        Assert.False(unknown.UsedInstalled);
    }

    [Fact]
    public void WindowsDirectoryFindsSystemFonts()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("仅 Windows 提供 DirectWrite 字体目录");
        var fonts = InstalledFontCatalog.SystemFonts();
        Assert.True(fonts.IsInstalled("arial") || fonts.IsInstalled("segoe ui"));
        Assert.False(fonts.IsInstalled(Guid.NewGuid().ToString("N")));
    }

    private static string Write(AssStyle style) => AssWriter.Write([], new(), SubtitleLayout.TranslationAbove, style, 20, "en", "zh", Ct);

    private static string[] StyleLine(string ass, string name) =>
        ass.Split(Environment.NewLine).Single(line => line.StartsWith($"Style: {name},", StringComparison.Ordinal)).Split(',');
}
