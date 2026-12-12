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
static void Set(object target, string name, object? value) =>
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

// 只调用模型文字的刷新逻辑，跳过构造时依赖 UI 消息循环的计时器。
var page = (ProjectViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ProjectViewModel));
var refreshModels = typeof(ProjectViewModel).GetMethod("RefreshModelTexts", flags)!;
var config = new AppSettings { Analyze = LlmRoute.Parse("claudecode:sonnet:LOW"), Translate = LlmRoute.Parse("claudecode:opus") };
refreshModels.Invoke(page, [config]);
Check(page.AnalyzeModelText == config.Analyze.ToString() && page.AnnotationModelText == "", "NotesFollowAnalysis");
page.AnnotationRoute = config.Translate;
refreshModels.Invoke(page, [config]);
Check(page.AnnotationModelText == page.LlmModelText, "SeparateNoteModelUsesRouteFormat");
refreshModels.Invoke(page, [config with { Analyze = config.Translate }]);
Check(page.AnalyzeModelText == page.LlmModelText && page.AnnotationModelText == "", "HideIdenticalNoteRoute");

// 直接触发布局变更后的刷新。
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
var buffer = new EditorBuffer(cues);
Set(editor, "buffer", buffer);
editor.DurationMs = 4200;
editor.ShowIssuesOnly = true;
Check(editor.Cues.Count == 2, "BilingualMissingTranslations");
ChangeLayout(SubtitleLayout.SourceOnly);
Check(editor.Cues.Count == 1 && editor.Cues[0].Id == 2, "SourceOnlyIssues");
editor.NextIssueCommand.Execute(null);
Check(editor.SelectedCue?.Id == 2, "SourceOnlyNextIssue");
ChangeLayout(SubtitleLayout.TranslationAbove);
Check(editor.Cues.Count == 2, "RestoreBilingualIssues");

var cue = editor.Cues[0];
cue.AnnotationRight = true;
cue.AnnotationStartMs = -1;
cue.AnnotationEndMs = 1200;
Check(!cue.AnnotationRight && cue.AnnotationStartMs == null && cue.AnnotationEndMs == null &&
    editor.TimingError == "" && buffer.Cues[0].Annotation == null && !buffer.CanUndo, "IgnoreEmptyNotePositionAndTimes");
cue.AnnotationText = "  ";
Check(cue.AnnotationText == "" && buffer.Cues[0].Annotation == null && !buffer.CanUndo, "IgnoreBlankNewNote");
cue.AnnotationText = "译注";
cue.AnnotationRight = true;
cue.AnnotationText = "";
var deleted = buffer.Cues[0].Annotation;
Check(deleted is { Manual: true, Visible: false, Right: true }, "ClearVisibleNoteIsManualDeletion");
cue.AnnotationRight = false;
cue.AnnotationEndMs = 800;
Check(ReferenceEquals(buffer.Cues[0].Annotation, deleted) && cue.AnnotationRight && cue.AnnotationEndMs == null,
    "KeepManualDeletionUnchanged");
cue.AnnotationText = "新译注";
Check(buffer.Cues[0].Annotation is { Manual: true, Text: "新译注" } && cue.HasAnnotation, "ReplaceDeletedNote");

// 用未完成的任务模拟命令状态，不启动模型请求。
var notifications = new HashSet<string?>();
editor.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
bool ReadOnlyChanged() => notifications.Contains(nameof(editor.ReadOnlyText)) && notifications.Contains(nameof(editor.IsEditable));
var host = new PipelineHost();
Set(editor, "host", host);
Set(host, "active", new TaskCompletionSource<Video2Subtitle.Core.Pipeline.PipelineResult>().Task);
Check(!editor.IsEditable && editor.ReadOnlyText is "项目正在处理，字幕暂时只读。" or
    "Processing the project. Subtitles are temporarily read-only.", "ProjectReadOnly");
editor.IsRetranslating = true;
Check(ReadOnlyChanged() && !editor.IsEditable && editor.ReadOnlyText is
    "正在重新翻译选中的条目，完成后可以继续编辑。" or "Retranslating the selected cues. You can keep editing when it finishes.",
    "RetranslatingReadOnly");
var command = editor.GenerateAnnotationCommand;
var execution = command.GetType().GetProperty("ExecutionTask")!;
var pending = new TaskCompletionSource();
notifications.Clear();
execution.SetValue(command, pending.Task);
Check(ReadOnlyChanged() && !editor.IsEditable && editor.ReadOnlyText is
    "正在生成译注，完成后可以继续编辑。" or "Generating a note. You can keep editing when it finishes.", "GeneratingNoteReadOnly");
Set(host, "active", null);
editor.IsRetranslating = false;
Check(!editor.IsEditable && editor.ReadOnlyText != "", "NoteStillReadOnlyUntilCompletion");
notifications.Clear();
pending.SetResult();
Check(ReadOnlyChanged() && editor.IsEditable && editor.ReadOnlyText == "", "NoteFinishedEditable");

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
row.ProviderIndex = 5;
Check(row.ShowModelList && row.ModelCandidates.SequenceEqual(SettingsChecks.ClaudeCodeModelCandidates(null)), "ClaudeFallback");
var setClaude = typeof(LlmRouteRow).GetMethod("SetClaudeCodeModels", flags)!;
var setAgy = typeof(LlmRouteRow).GetMethod("SetAntigravityModels", flags)!;
row.Model = "custom";
setClaude.Invoke(row, [new ModelListStatus(true, "", ["opus"])]);
setAgy.Invoke(row, [new ModelListStatus(true, "", ["gemini-4-hydrogen-low"])]);
Check(row.ModelCandidates.Single() == "opus" && row.Model == "custom", "ClaudeCatalogPreservesCustomModel");
row.Model = row.ModelCandidates.Single();
row.ProviderIndex = 4;
Check(row.ShowModelList && row.ModelCandidates.Single() == "gemini-4-hydrogen-low" &&
    row.ThinkingLevels[row.ThinkingIndex] == "HIGH" && row.ThinkingLevels.Length == 6, "AntigravityCatalogAndEffort");
row.Model = row.ModelCandidates.Single();
preferences.AgyPath = "new-agy";
Check(row.ModelCandidates.SequenceEqual(SettingsChecks.AntigravityModelCandidates(null)) &&
    row.Model == "gemini-4-hydrogen-low", "AntigravityPathResetsCatalogOnly");
row.ProviderIndex = 5;
Check(row.Model == "opus" && row.ThinkingLevels[row.ThinkingIndex] == "HIGH", "RestoreClaudeDraftAndEffort");
preferences.ClaudePath = "new-claude";
Check(row.ModelCandidates.Length == 8, "ClaudePathResetsCatalog");
row.ProviderIndex = 1;
Check(row.ShowModelList && row.ModelCandidates.Length == 0, "EmptyEndpointCatalog");
row.EndpointModels = ["qwen3:14b"];
Check(row.ModelCandidates.Single() == "qwen3:14b", "EndpointCatalog");
row.ProviderIndex = 6;
Check(row.Model == "gpt-test" && row.ModelCandidates.Length == 2, "CodexCatalogUnaffected");
'@ | Out-File -LiteralPath (Join-Path $work 'Program.cs') -Encoding utf8NoBOM
    $bin = Join-Path $work 'bin'
    & dotnet build $project "-p:AppDirectory=$folder" -o $bin -nologo -v:q -nodeReuse:false -p:UseSharedCompilation=false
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
