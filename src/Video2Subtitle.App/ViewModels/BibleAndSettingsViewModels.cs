using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.App.ViewModels;

// 绑定契约：属性名由 Claude 的 XAML 使用，逻辑由 codex 实现。改名前先同步 docs/UI.md。

public sealed partial class CharacterRow : ObservableObject
{
    [ObservableProperty]
    public partial string Source { get; set; } = "";

    [ObservableProperty]
    public partial string Target { get; set; } = "";

    [ObservableProperty]
    public partial string Gender { get; set; } = "";

    [ObservableProperty]
    public partial string Notes { get; set; } = "";
}

public sealed partial class TermRow : ObservableObject
{
    [ObservableProperty]
    public partial string Source { get; set; } = "";

    [ObservableProperty]
    public partial string Target { get; set; } = "";

    [ObservableProperty]
    public partial string Note { get; set; } = "";
}

public sealed partial class BibleViewModel : ObservableObject
{
    [ObservableProperty]
    public partial string Synopsis { get; set; } = "";

    [ObservableProperty]
    public partial string Tone { get; set; } = "";

    public ObservableCollection<CharacterRow> Characters { get; } = [];

    public ObservableCollection<TermRow> Terms { get; } = [];

    /// <summary>「12 月 6 日 01:43 分析  Gemini 4 Argon」</summary>
    [ObservableProperty]
    public partial string AnalyzedText { get; set; } = "";

    /// <summary>术语或角色有改动、尚未重译时为 true。</summary>
    [ObservableProperty]
    public partial bool IsDirty { get; set; }

    [RelayCommand]
    private void AddCharacter() => Characters.Add(new CharacterRow());

    [RelayCommand]
    private void RemoveCharacter(CharacterRow row) => Characters.Remove(row);

    [RelayCommand]
    private void AddTerm() => Terms.Add(new TermRow());

    [RelayCommand]
    private void RemoveTerm(TermRow row) => Terms.Remove(row);

    /// <summary>用当前术语表重新翻译全片。</summary>
    [RelayCommand]
    private void Retranslate()
    {
    }

    [RelayCommand]
    private void Reanalyze()
    {
    }
}

public sealed partial class LlmRouteRow : ObservableObject
{
    public required string Purpose { get; init; }

    public required string Description { get; init; }

    // 行模板里的下拉选项（DataTemplate 内拿不到页面 ViewModel）
    public string[] Providers => SettingsViewModel.ProviderNames;

    public string[] ThinkingLevels => SettingsViewModel.ThinkingLevelNames;

    public string[] ServiceTiers { get; } = Enum.GetNames<ServiceTier>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAiStudio))]
    public partial int ProviderIndex { get; set; }

    public bool IsAiStudio => ProviderIndex == (int)LlmProvider.AiStudio;

    partial void OnProviderIndexChanged(int value)
    {
        if (value != (int)LlmProvider.AiStudio) ServiceTierIndex = (int)ServiceTier.Standard;
    }

    [ObservableProperty]
    public partial int ServiceTierIndex { get; set; }

    [ObservableProperty]
    public partial string Model { get; set; } = "";

    [ObservableProperty]
    public partial int ThinkingIndex { get; set; }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    public string[] Themes { get; } = ["深色", "浅色", "跟随系统"];

    [ObservableProperty]
    public partial int ThemeIndex { get; set; }

    // ---- 语音识别 ----
    [ObservableProperty]
    public partial string OpenRouterKeyRef { get; set; } = "env:OR_API";

    /// <summary>「已从环境变量 OR_API 读取」或错误说明。</summary>
    [ObservableProperty]
    public partial string OpenRouterKeyStatus { get; set; } = "";

    [ObservableProperty]
    public partial string SttModel { get; set; } = "microsoft/mai-transcribe-2.5";

    // ---- 大模型 ----
    internal static readonly string[] ProviderNames = ["Vertex AI", "OpenRouter", "AI Studio"];

    internal static readonly string[] ThinkingLevelNames = ["MINIMAL", "LOW", "MEDIUM", "HIGH"];

    public string[] Providers => ProviderNames;

    public string[] ThinkingLevels => ThinkingLevelNames;

    public ObservableCollection<LlmRouteRow> Routes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiStudioKeyStatus))]
    public partial string AiStudioKeyRef { get; set; } = "env:GEMINI_API_KEY";

    public string AiStudioKeyStatus => AiStudioKeyRef.StartsWith("env:", StringComparison.Ordinal) ||
        AiStudioKeyRef.StartsWith("dpapi:", StringComparison.Ordinal) ? new SecretRef(AiStudioKeyRef).ToString() :
        "请填写环境变量引用（如 env:GEMINI_API_KEY）或 DPAPI 密文。";

    [ObservableProperty]
    public partial string VertexCredentialsPath { get; set; } = "";

    [ObservableProperty]
    public partial string VertexCredentialsStatus { get; set; } = "";

    [ObservableProperty]
    public partial string VertexProjectId { get; set; } = "";

    [ObservableProperty]
    public partial string VertexLocation { get; set; } = "global";

    /// <summary>翻译方式：0 实时（默认），1 批量（Vertex batch，五折，只看原文上下文）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBatchTranslation))]
    public partial int TranslationModeIndex { get; set; }

    public bool IsBatchTranslation => TranslationModeIndex == 1;

    /// <summary>batch 输入输出的临时位置，形如 gs://桶名/前缀。</summary>
    [ObservableProperty]
    public partial string VertexBatchBucket { get; set; } = "";

    // ---- 断句与时间轴（动画预设） ----
    [ObservableProperty]
    public partial double SourceSoftLimit { get; set; } = 16;

    [ObservableProperty]
    public partial double SourceHardLimit { get; set; } = 24;

    [ObservableProperty]
    public partial double TranslationLimit { get; set; } = 20;

    [ObservableProperty]
    public partial double MinDurationSec { get; set; } = 1.0;

    [ObservableProperty]
    public partial double MaxDurationSec { get; set; } = 7.0;

    [ObservableProperty]
    public partial double CpsWarning { get; set; } = 9;

    [ObservableProperty]
    public partial bool UseFansubPunctuation { get; set; } = true;

    // ---- 外部工具 ----
    [ObservableProperty]
    public partial string FfmpegPath { get; set; } = "";

    [ObservableProperty]
    public partial string FfmpegStatus { get; set; } = "";

    [ObservableProperty]
    public partial string MpvPath { get; set; } = "";

    [ObservableProperty]
    public partial string MpvStatus { get; set; } = "";

    [ObservableProperty]
    public partial bool MpvDisableUpscale { get; set; } = true;

    [ObservableProperty]
    public partial string ProjectsRoot { get; set; } = "";

    [RelayCommand]
    private Task BrowseCredentialsAsync() => Task.CompletedTask;

    [RelayCommand]
    private Task BrowseMpvAsync() => Task.CompletedTask;

    [RelayCommand]
    private Task BrowseFfmpegAsync() => Task.CompletedTask;

    [RelayCommand]
    private Task BrowseProjectsRootAsync() => Task.CompletedTask;

    [RelayCommand]
    private Task TestConnectionsAsync() => Task.CompletedTask;
}
