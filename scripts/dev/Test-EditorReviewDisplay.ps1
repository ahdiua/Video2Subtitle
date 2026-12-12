# 用 App 自带的 .NET 和 PRI 验证真实 VM，避免依赖 pwsh 进程的运行时和资源目录。
param([string]$AppDirectory = (Join-Path $PSScriptRoot '../../src/Video2Subtitle.App/bin/unpackaged/Debug/net11.0-windows10.0.26100.0/win-x64'))
$ErrorActionPreference = 'Stop'
$folder = (Resolve-Path -LiteralPath $AppDirectory).Path
$work = [IO.Directory]::CreateTempSubdirectory('v2s-editor-check-').FullName
try {
    $project = Join-Path $work 'EditorCheck.csproj'
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0-windows10.0.26100.0</TargetFramework>
    <SupportedOSPlatformVersion>10.0.17763.0</SupportedOSPlatformVersion>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Video2Subtitle.App" HintPath="$(AppDirectory)/Video2Subtitle.App.dll" />
    <Reference Include="Video2Subtitle.Core" HintPath="$(AppDirectory)/Video2Subtitle.Core.dll" />
    <Reference Include="CommunityToolkit.Mvvm" HintPath="$(AppDirectory)/CommunityToolkit.Mvvm.dll" />
  </ItemGroup>
</Project>
'@ | Out-File -LiteralPath $project -Encoding utf8NoBOM
    @'
using System.Reflection;
using System.Text.RegularExpressions;
using Video2Subtitle.App.ViewModels;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
static void Set(object target, string name, object value) =>
    target.GetType().GetField(name, flags)!.SetValue(target, value);
static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"通过 {name}");
}

Environment.SetEnvironmentVariable("V2S_DEMO", "sample");
var samples = typeof(EditorViewModel).Assembly.GetType("Video2Subtitle.App.ViewModels.SampleData", true)!;
var sample = (EditorViewModel)samples.GetMethod("Editor")!.Invoke(null, null)!;
Check(sample.EditStartText == sample.SelectedCue!.StartText && sample.EditEndText == sample.SelectedCue.EndText,
    "SampleInspectorUsesSelectedTimecodes");

var project = new Project { Id = "example", VideoPath = "example.mkv" };
var stamp = DateTimeOffset.Parse("2026-12-06T22:23:00+00:00");
project.Stages[StageName.Analyze] = new(StageStatus.Done, stamp.AddHours(1));
var bible = new FilmBible("概要", "平和", [], []);
var vm = new BibleViewModel();
foreach (string evidence in new[] { "stamp", "log", "unknown" })
{
    project.LastAnalysis = evidence == "stamp" ? new(stamp, "analysis-model") : null;
    var document = new BibleDocument(project, bible, null, [], "file", "cues", false, null)
        { LastLoggedAnalysis = evidence == "log" ? new(stamp, "logged-model") : null };
    Set(vm, "document", document);
    Set(vm, "draft", bible);
    typeof(BibleViewModel).GetMethod("RefreshInfo", flags)!.Invoke(vm, null);
    string model = evidence switch { "stamp" => "analysis-model", "log" => "logged-model", _ => project.Options.Analyze.Model };
    Check(vm.AnalyzedText.Contains(model, StringComparison.Ordinal) && !Regex.IsMatch(vm.AnalyzedText, @"\d{2}:\d{2}"),
        $"AnalysisDisplayShowsModelOnly({evidence})");
}

// 直接触发布局变更后的刷新，不启动项目页依赖的 UI 消息循环。
var editor = new EditorViewModel();
void ChangeLayout(SubtitleLayout layout)
{
    project.Options = project.Options with { Layout = layout };
    typeof(EditorViewModel).GetMethod("RefreshReviewLayout", flags)!.Invoke(editor, null);
}
Cue[] cues = [
    new() { Id = 1, Source = "第一句", StartMs = 0, EndMs = 2000 },
    new() { Id = 2, Source = "第二句", StartMs = 2200, EndMs = 4200, SourceFix = "修正" }
];
var overview = new ProjectOverview(project, [], [], [], 32, [], [], 2, 0);
Set(editor, "document", new EditorDocument(project, cues, [], "hash", overview, false));
Set(editor, "buffer", new EditorBuffer(cues));
editor.ShowIssuesOnly = true;
Check(editor.Cues.Count == 2, "BilingualMissingTranslations");
ChangeLayout(SubtitleLayout.SourceOnly);
Check(editor.Cues.Count == 1 && editor.Cues[0].Id == 2, "SourceOnlyIssues");
editor.NextIssueCommand.Execute(null);
Check(editor.SelectedCue?.Id == 2, "SourceOnlyNextIssue");
ChangeLayout(SubtitleLayout.TranslationAbove);
Check(editor.Cues.Count == 2, "RestoreBilingualIssues");

var row = new LlmRouteRow { Purpose = "Translate", Description = "test", ProviderIndex = 6 };
Check(row.IsCodex && row.CodexName == "Codex" && row.Model == CodexSettings.DefaultModel, "CodexRoute");
row.ThinkingIndex = Array.IndexOf(row.ThinkingLevels, "LOW");
var initialLevels = row.ThinkingLevels;
row.ThinkingIndex = -1;
Check(ReferenceEquals(initialLevels, row.ThinkingLevels) && row.ThinkingLevels[row.ThinkingIndex] == "LOW", "CodexIgnoreTransientDeselection");
var setModels = typeof(LlmRouteRow).GetMethod("SetCodexModels", flags)!;
setModels.Invoke(row, [new CodexModel[] { new(CodexSettings.DefaultModel, ["LOW", "HIGH"]) }]);
Check(row.ModelCandidates.Single() == CodexSettings.DefaultModel && row.ThinkingIndex == 0 && row.ThinkingLevels.Length == 3, "CodexCatalog");
row.ProviderIndex = 5;
Check(!row.IsCodex && row.Model == ClaudeCodeSettings.DefaultModel && row.ThinkingLevels[row.ThinkingIndex] == "LOW", "CodexToClaude");
row.ProviderIndex = 6;
Check(row.IsCodex && row.Model == CodexSettings.DefaultModel && row.ThinkingLevels[row.ThinkingIndex] == "LOW", "RestoreCodex");
var preferences = new SettingsViewModel();
preferences.Routes.Add(row);
Check(preferences.CodexUse.IsUsed && row.ShowModelList && !row.IsOpenAiCompatible, "CodexShowsCardAndListWithoutPrices");
setModels.Invoke(row, [new CodexModel[] { new(CodexSettings.DefaultModel, ["LOW", "HIGH"]), new("gpt-test", ["MEDIUM", "HIGH"]) }]);
row.Model = "gpt-test";
Check(row.ThinkingIndex == 2 && row.ThinkingLevels[0] == "MEDIUM", "CodexOmitsUnsupportedEffort");
row.ThinkingIndex = 1;
row.ProviderIndex = 0;
Check(!preferences.CodexUse.IsUsed && !row.ShowModelList, "HideInactiveCodexCard");
row.ProviderIndex = 6;
Check(row.Model == "gpt-test" && row.ThinkingLevels[row.ThinkingIndex] == "HIGH", "RestoreCodexDraftAndEffort");
'@ | Out-File -LiteralPath (Join-Path $work 'Program.cs') -Encoding utf8NoBOM
    $bin = Join-Path $work 'bin'
    & dotnet build $project "-p:AppDirectory=$folder" -o $bin -nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw '编译编辑器自查程序失败' }
    $stage = Join-Path $work 'app'
    Copy-Item -LiteralPath $folder -Destination $stage -Recurse
    foreach ($ext in 'exe', 'dll') {
        Copy-Item -LiteralPath (Join-Path $bin "EditorCheck.$ext") -Destination $stage
    }
    foreach ($ext in 'runtimeconfig.json', 'deps.json', 'pri') {
        Copy-Item -LiteralPath (Join-Path $stage "Video2Subtitle.App.$ext") -Destination (Join-Path $stage "EditorCheck.$ext")
    }
    & (Join-Path $stage 'EditorCheck.exe')
    if ($LASTEXITCODE -ne 0) { throw '编辑器自查失败' }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
