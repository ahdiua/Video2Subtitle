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

    // Windows 11 自带的 Noto Sans SC、Noto Serif SC 是可变字体，libass 只取到最细的默认实例再假粗，预设不能引用它们。
    [Fact]
    public void PresetsAvoidWindowsVariableNotoAndFallBackToStaticSystemFonts()
    {
        string[] variable = ["Noto Sans SC", "Noto Serif SC"];
        foreach (string id in AssStyle.PresetIds)
        {
            var style = AssStyle.Load(id);
            string[] names = [style.FontName, .. style.FontFallbacks ?? [], .. style.JapaneseFonts ?? [],
                .. style.Secondary is { } line ? [line.FontName, .. line.FontFallbacks ?? []] : (string[])[]];
            Assert.DoesNotContain(names, name => variable.Contains(name, StringComparer.OrdinalIgnoreCase));
        }
        // 只有 Windows 11 自带字体时，旧的两套样式用微软雅黑和 Yu Gothic 的真粗体。
        var windows = new InstalledFontCatalog(["Noto Sans SC", "Noto Serif SC", "Microsoft YaHei", "Yu Gothic"]);
        foreach (string id in (string[])["ass-anime", "ass-default"])
        {
            var resolved = AssStyle.Load(id).ResolveFonts(windows);
            Assert.True(resolved.Bold);
            Assert.Equal(("Microsoft YaHei", "Microsoft YaHei", "Yu Gothic"),
                (resolved.FontName, resolved.Secondary!.FontName, resolved.JapaneseFont));
        }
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
    public void SkipsVariableFontsInBothChainsAndReportsThePreferredFont()
    {
        var catalog = new InstalledFontCatalog(["Microsoft YaHei", "Yu Gothic"],
            ["noto sans cjk sc", "Source Han Sans SC", "Noto Sans CJK JP", "Source Han Sans JP", "Noto Sans JP"]);
        var style = AssStyle.Load("ass-anime").ResolveFonts(catalog);
        Assert.Equal("Microsoft YaHei", style.FontName);
        Assert.Equal("Microsoft YaHei", style.Secondary!.FontName);
        Assert.Equal("Yu Gothic", style.JapaneseFont);

        var fonts = AssStyle.DescribeFonts("ass-anime", SubtitleLayout.TranslationAbove, "ja", "zh", catalog);
        Assert.Equal(["Microsoft YaHei", "Yu Gothic"], fonts.Select(f => f.UsedFont));
        Assert.All(fonts, f =>
        {
            Assert.True(f.PreferredIsVariable);
            Assert.False(f.PreferredInstalled);
            Assert.True(f.UsedInstalled);
        });
    }

    [Fact]
    public void StaticFontWithTheSameNameRemainsUsable()
    {
        var catalog = new InstalledFontCatalog(["Noto Sans CJK SC"], ["noto sans cjk sc"]);
        var font = Assert.Single(AssStyle.DescribeFonts("ass-anime", SubtitleLayout.TranslationOnly, "ja", "zh", catalog));
        Assert.Equal(font.PreferredFont, font.UsedFont);
        Assert.True(font.PreferredInstalled);
        Assert.True(font.UsedInstalled);
        Assert.False(font.PreferredIsVariable);
    }

    [Fact]
    public void KeepsThePreferredFontNameWhenTheChainHasNoUsableFont()
    {
        var catalog = new InstalledFontCatalog([], ["Noto Sans CJK SC", "Source Han Sans SC"]);
        var font = Assert.Single(AssStyle.DescribeFonts("ass-default", SubtitleLayout.TranslationOnly, "ja", "zh", catalog));
        Assert.Equal(font.PreferredFont, AssStyle.Load("ass-default").ResolveFonts(catalog).FontName);
        Assert.Equal(font.PreferredFont, font.UsedFont);
        Assert.True(font.PreferredIsVariable);
        Assert.False(font.PreferredInstalled);
        Assert.False(font.UsedInstalled);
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
        Assert.False(target.PreferredIsVariable);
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
        Assert.False(unknown.PreferredIsVariable);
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

    [Fact]
    public void WindowsDirectoryDetectsVariableNotoSansScWhenPresent()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("仅 Windows 提供 DirectWrite 字体目录");
        const string name = "Noto Sans SC";
        // 预设已移除该字体，专为实测加入检查名单。
        var namesToCheck = new HashSet<string>(AssStyle.PresetFontNames, StringComparer.OrdinalIgnoreCase) { name };
        var fonts = DirectWriteFonts.ReadCatalog(namesToCheck);
        Assert.True(fonts.IsInstalled("Segoe UI") || fonts.IsInstalled("Arial"));
        string systemVf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "NotoSansSC-VF.ttf");
        if (!File.Exists(systemVf)) Assert.Skip("系统没有自带 Noto Sans SC 可变字体");
        // 不看 IsVariable：本机另装了同名静态版时，它按设计返回 false。
        Assert.True(fonts.HasVariableFace(name));
    }

    [Fact]
    public void FontConfigListingSeparatesStaticAndVariableFiles()
    {
        // 结构取自 fc-list 实测：可变字体文件有整体项、命名实例，以及一个两项都为 False 的默认实例。
        const string output = """
            N	Noto Sans SC
            N	Noto Sans SC Medium
            F	False	True	/fonts/NotoSansSC-VF.ttf
            N	Noto Sans SC
            F	True	False	/fonts/NotoSansSC-VF.ttf
            N	Noto Sans SC
            N	NotoSansSC-Thin
            F	False	False	/fonts/NotoSansSC-VF.ttf
            N	Microsoft YaHei
            N	微软雅黑
            N	MicrosoftYaHei
            F	False	False	/fonts/msyh.ttc
            N	Noto Sans JP
            N	Noto Sans JP Medium
            N	NotoSansJP-Medium
            F	False	False	/fonts/NotoSansJP-Medium.ttf
            N	Noto Sans CJK SC
            F	False		/fonts/old-fontconfig.otf

            """;
        var check = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Noto Sans SC", "Noto Sans SC Medium", "Microsoft YaHei", "微软雅黑", "Noto Sans JP Medium", "noto sans cjk sc", "Yu Gothic" };
        var fonts = FontConfigFonts.Parse(output.ReplaceLineEndings("\n"), check);
        Assert.True(fonts.Known);
        Assert.True(fonts.IsVariable("Noto Sans SC"));
        Assert.True(fonts.IsVariable("noto sans sc medium"));
        Assert.True(fonts.IsInstalled("Microsoft YaHei"));
        Assert.True(fonts.IsInstalled("微软雅黑"));
        Assert.True(fonts.IsInstalled("Noto Sans JP Medium"));
        Assert.True(fonts.IsInstalled("Noto Sans CJK SC"));      // 旧版 fontconfig 没有 namedinstance 字段
        Assert.False(fonts.IsInstalled("Noto Sans JP"));          // 不在检查名单里
        Assert.False(fonts.IsInstalled("Yu Gothic"));
        Assert.False(fonts.IsVariable("Yu Gothic"));

        var style = AssStyle.Load("ass-shadow").ResolveFonts(fonts);
        Assert.Equal("Microsoft YaHei", style.FontName);
        Assert.False(new InstalledFontCatalog(null).Known);
        Assert.True(FontConfigFonts.Parse("", check).Known);    // fc-list 能跑但没有字体：确实一个都没装
    }

    [Fact]
    public void FontConfigDirectoryIsUsedOutsideWindows()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows 用 DirectWrite");
        var fonts = InstalledFontCatalog.SystemFonts();
        Assert.False(fonts.IsInstalled(Guid.NewGuid().ToString("N")));
        if (OperatingSystem.IsLinux()) Assert.True(fonts.Known, "Linux 上应能通过 fc-list 读取字体目录");
    }

    private static string Write(AssStyle style) => AssWriter.Write([], new(), SubtitleLayout.TranslationAbove, style, 20, "en", "zh", Ct);

    private static string[] StyleLine(string ass, string name) =>
        ass.Split(Environment.NewLine).Single(line => line.StartsWith($"Style: {name},", StringComparison.Ordinal)).Split(',');
}
