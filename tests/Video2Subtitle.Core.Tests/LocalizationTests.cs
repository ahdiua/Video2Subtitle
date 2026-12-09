using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Localization;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

internal static class TestLanguage
{
    [ModuleInitializer]
    internal static void Initialize() => UiCulture.Set("zh-CN");
}

public sealed class LocalizationTests
{
    [Theory]
    [InlineData(InterfaceLanguage.System, "zh", "zh-CN")]
    [InlineData(InterfaceLanguage.System, "zh-TW", "zh-CN")]
    [InlineData(InterfaceLanguage.System, "zh-HK", "zh-CN")]
    [InlineData(InterfaceLanguage.System, "en", "en-US")]
    [InlineData(InterfaceLanguage.System, "ja", "en-US")]
    [InlineData(InterfaceLanguage.System, "fr", "en-US")]
    [InlineData(InterfaceLanguage.SimplifiedChinese, "en", "zh-CN")]
    [InlineData(InterfaceLanguage.English, "zh-CN", "en-US")]
    public void ResolvesInterfaceLanguage(InterfaceLanguage choice, string system, string expected)
    {
        Assert.Equal(expected, UiCulture.Resolve(choice, system));
        Assert.Equal("en-US", UiCulture.Resolve(choice, system, "en-US"));
        Assert.Equal("zh-CN", UiCulture.Resolve(choice, system, "zh-CN"));
        Assert.Equal(expected, UiCulture.Resolve(choice, system, "fr-FR"));
    }

    [Fact]
    public async Task OldSettingsFollowSystemAndLanguageRoundTrips()
    {
        string path = Path.GetTempFileName();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(path, "{}", ct);
            var store = new SettingsStore(path);
            var settings = await store.LoadAsync(ct);
            Assert.Equal(InterfaceLanguage.System, settings.InterfaceLanguage);
            foreach (var language in Enum.GetValues<InterfaceLanguage>())
            {
                await store.SaveAsync(settings with { InterfaceLanguage = language }, ct);
                Assert.Equal(language, (await store.LoadAsync(ct)).InterfaceLanguage);
                Assert.Contains($"\"interfaceLanguage\": \"{language}\"", await File.ReadAllTextAsync(path, ct));
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CoreUsesInterfaceCultureForMessages()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("Extract audio", WorkspaceProgress.Name(StageName.Extract));
            Assert.Equal("Proofread source", WorkspaceProgress.Name(StageName.Proofread));
            Assert.Equal("The source-only layout doesn't need Translate.",
                UiCulture.Format(Messages.StageNotNeededForSourceOnly, WorkspaceProgress.Name(StageName.Translate)));
            Assert.Equal("Proofread source isn't needed with the current settings.",
                UiCulture.Format(Messages.StageNotNeeded, WorkspaceProgress.Name(StageName.Proofread)));
            Assert.Equal("Enter an integer from 1 to 64.", SettingsLimits.OpenAiConcurrencyError(0));
            Assert.StartsWith("Expected route format: ", Assert.Throws<ArgumentException>(() => LlmRoute.Parse("invalid")).Message);
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    [Fact]
    public void ProgressAndFailuresUseCodesAcrossLanguages()
    {
        var p = new PipelineProgress(StageName.Translate, PipelineEvent.Ended, 0, 1, 0, "失败");
        Assert.Equal(WorkspaceStageState.Done, WorkspaceProgress.Map(p)!.State);
        Assert.Equal(WorkspaceStageState.Running, WorkspaceProgress.Map(p with { Signal = PipelineSignal.WaitingForCloud })!.State);
        Assert.Equal(0, WorkspaceProgress.Map(p with { Stage = StageName.Transcribe, Event = PipelineEvent.Progress,
            Signal = PipelineSignal.Transcribing, Message = "" })!.Progress);
        Assert.Equal(PipelineFailure.None, PipelineErrors.Classify(new IOException("预算 / 密钥 / 其他任务使用")));
        Assert.Equal(PipelineFailure.Budget, PipelineErrors.Classify(new Exception("", new LlmBudgetException(""))));
        Assert.Equal(PipelineFailure.AiStudioKey, PipelineErrors.Classify(new InvalidOperationException("").WithFailure(PipelineFailure.AiStudioKey)));
        var plan = new RunPlan([StageName.Analyze], false);
        Assert.True(plan.SameWork(plan with { RerunReason = "Different language" }));
        Assert.False(plan.SameWork(plan with { GlossaryChanged = true }));
        Assert.False(plan.SameWork(plan with { ReplacedEditCount = 1 }));
    }

    [Fact]
    public void KanaReviewSurvivesLanguageChangeAndKeepsOtherNotes()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            var cue = new Cue { Id = 1, Source = "a", ReviewNote = "拆分后译文按比例切开，请核对" };
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            ChineseTextReview.SetKanaReview(cue, true);
            Assert.EndsWith("Check the translation for Japanese kana", cue.ReviewNote);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            Assert.Equal(CueEditing.SplitReview, CueEditing.Translation(cue, "新").ReviewNote);
            cue.NoteWithoutKana = null;
            cue.ReviewNote = CueEditing.SplitReview + "；译文混入日文假名，请复核";
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("拆分后译文按比例切开，请核对", CueEditing.Translation(cue, "new").ReviewNote);
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    private static string RepositoryRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Video2Subtitle.slnx"))) return dir.FullName;
        throw new DirectoryNotFoundException("Video2Subtitle.slnx");
    }

    [Fact]
    public void ModelPromptAndGlossaryFeedbackAreIndependentOfInterfaceLanguage()
    {
        var original = CultureInfo.CurrentUICulture;
        var old = new FilmBible("故事", "平静", [], [new("A", "甲")]);
        var edited = old with { Terms = [new("A", "乙")] };
        (string, string) Request() => (ProjectTranslation.RenderPrompt("{language} {limit} {bible}", "zh", edited, 15, true),
            BibleStore.RevisionFeedback(old, edited, "hint"));
        try
        {
            var chinese = Request();
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal(chinese, Request());
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    private static Dictionary<string, string> Resources(string relative) =>
        XDocument.Load(Path.Combine(RepositoryRoot(), "src", relative)).Root!.Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string)e.Element("value")!, StringComparer.Ordinal);

    [Theory]
    [InlineData("Video2Subtitle.App/Strings/zh-CN/Resources.resw", "Video2Subtitle.App/Strings/en-US/Resources.resw")]
    [InlineData("Video2Subtitle.Core/Localization/Messages.resx", "Video2Subtitle.Core/Localization/Messages.en.resx")]
    public void ResourceKeysValuesAndPlaceholdersMatch(string chinese, string english)
    {
        var zh = Resources(chinese);
        var en = Resources(english);
        Assert.NotEmpty(zh);
        Assert.Equal(zh.Keys.Order(), en.Keys.Order());
        foreach (var (key, value) in zh)
        {
            Assert.False(string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(en[key]), key);
            Assert.Equal(CompositeFormat.Parse(value).MinimumArgumentCount, CompositeFormat.Parse(en[key]).MinimumArgumentCount);
            Assert.True(Arguments(value).SequenceEqual(Arguments(en[key])), key);
        }
        static IEnumerable<string> Arguments(string value) =>
            Regex.Matches(value, @"(?<!\{)\{\d+[^{}]*\}").Select(m => m.Value).Order();
    }

    private static IEnumerable<string> SourceFiles(string folder, string extension)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*" + extension)) yield return file;
        foreach (var dir in Directory.EnumerateDirectories(folder))
            if (Path.GetFileName(dir) is not ("bin" or "obj"))
                foreach (var file in SourceFiles(dir, extension)) yield return file;
    }

    private static bool IsCjk(string text) => text.EnumerateRunes().Any(r =>
        r.Value is >= 0x3040 and <= 0x30ff or >= 0x31f0 and <= 0x31ff or >= 0xff66 and <= 0xff9f or
            >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af);

    [Fact]
    public void AppXamlUsesResourcesForInterfaceText()
    {
        var resources = Resources("Video2Subtitle.App/Strings/zh-CN/Resources.resw");
        foreach (var file in SourceFiles(Path.Combine(RepositoryRoot(), "src/Video2Subtitle.App"), ".xaml"))
        {
            var doc = XDocument.Load(file);
            foreach (var node in doc.Descendants())
            {
                foreach (var attribute in node.Attributes()) Assert.False(IsCjk(attribute.Value), file + " " + attribute);
                foreach (var text in node.Nodes().OfType<XText>()) Assert.False(IsCjk(text.Value), file + " " + text.Value);
                if (node.Attribute(XName.Get("Uid", "http://schemas.microsoft.com/winfx/2006/xaml")) is { } uid)
                    Assert.Contains(resources.Keys, k => k.StartsWith(uid.Value + ".", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void AppCSharpUsesResourcesForInterfaceText()
    {
        var resources = Resources("Video2Subtitle.App/Strings/zh-CN/Resources.resw");
        foreach (var file in SourceFiles(Path.Combine(RepositoryRoot(), "src/Video2Subtitle.App"), ".cs"))
        {
            var ct = TestContext.Current.CancellationToken;
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file), cancellationToken: ct).GetRoot(ct);
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                if (call.Expression.ToString() is "AppText.Get" or "AppText.Format" &&
                    call.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax key)
                    Assert.True(resources.ContainsKey(key.Token.ValueText), key.ToString());
            foreach (var token in root.DescendantTokens().Where(t => t.Parent is LiteralExpressionSyntax or InterpolatedStringTextSyntax))
            {
                if (!IsCjk(token.ValueText)) continue;
                var parents = token.Parent!.AncestorsAndSelf().ToArray();
                if (parents.OfType<InvocationExpressionSyntax>().Any(c => c.Expression.ToString() == "Debug.WriteLine")) continue;
                if (Path.GetFileName(file) == "SampleData.cs" && IsSampleContent(parents)) continue;
                Assert.Fail($"{file}({token.GetLocation().GetLineSpan().StartLinePosition.Line + 1}): {token.ValueText}");
            }
        }
    }

    // 白名单仅含演示作品、台词及角色术语。最近项目的首个参数是片名，其余为界面文案。
    private static bool IsSampleContent(SyntaxNode[] parents) =>
        parents.OfType<VariableDeclaratorSyntax>().Any(v => v.Identifier.ValueText is "lines" or "characters" or "terms") ||
        parents.OfType<AssignmentExpressionSyntax>().Any(a => a.Left.ToString() is "vm.Title" or "vm.FilePath" or "Synopsis" or "Tone" ||
            a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SourceFix" }) ||
        parents.OfType<ImplicitObjectCreationExpressionSyntax>().Any(c => parents.Contains(c.ArgumentList.Arguments[0]) &&
            parents.OfType<InvocationExpressionSyntax>().Any(i => i.Expression.ToString() == "vm.Recent.Add"));
}
