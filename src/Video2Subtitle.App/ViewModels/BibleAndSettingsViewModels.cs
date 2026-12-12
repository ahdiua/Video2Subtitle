using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

// 绑定契约：页面 XAML 按名字绑定这些属性和命令，改名时要同步修改对应页面。

public sealed partial class CharacterRow : ObservableObject
{
    internal Video2Subtitle.Core.Models.Character? Original { get; init; }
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
    internal Video2Subtitle.Core.Models.Term? Original { get; init; }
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

    [RelayCommand(CanExecute = nameof(IsEditable))]
    private void AddCharacter() { if (IsEditable) Characters.Add(new CharacterRow()); }

    [RelayCommand(CanExecute = nameof(IsEditable))]
    private void RemoveCharacter(CharacterRow row) { if (IsEditable) Characters.Remove(row); }

    [RelayCommand(CanExecute = nameof(IsEditable))]
    private void AddTerm() { if (IsEditable) Terms.Add(new TermRow()); }

    [RelayCommand(CanExecute = nameof(IsEditable))]
    private void RemoveTerm(TermRow row) { if (IsEditable) Terms.Remove(row); }
}

public sealed partial class LlmRouteRow : ObservableObject
{
    public required string Purpose { get; init; }

    public required string Description { get; init; }

    // 行模板里的下拉选项（DataTemplate 内拿不到页面 ViewModel）
    public string[] Providers => SettingsViewModel.ProviderNames;

    // 订阅 CLI 本机没装时，下拉框里这一项灰掉、不能选；已经选中的保留，卡片里会提示找不到
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AntigravityName))]
    public partial bool AntigravityAvailable { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ClaudeCodeName))]
    public partial bool ClaudeCodeAvailable { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CodexName))]
    public partial bool CodexAvailable { get; set; } = true;
    public string CodexName => NameFor(LlmProvider.Codex, CodexAvailable);
    public string AntigravityName => NameFor(LlmProvider.Antigravity, AntigravityAvailable);
    public string ClaudeCodeName => NameFor(LlmProvider.ClaudeCode, ClaudeCodeAvailable);
    private static string NameFor(LlmProvider provider, bool available)
    {
        string name = SettingsViewModel.ProviderNames[SettingsViewModel.ProviderIndexFor(provider)];
        return available ? name : AppText.Format("ProviderNotDetected", name);
    }

    public string[] ThinkingLevels => IsCodex ? codexLevelNames : UsesCliEffort ? SettingsViewModel.AntigravityThinkingLevelNames : SettingsViewModel.ThinkingLevelNames;
    private string[] ThinkingCodes => IsCodex ? codexEfforts : UsesCliEffort ? SettingsViewModel.AntigravityThinkingCodes : SettingsViewModel.ThinkingCodes;
    internal string? ThinkingLevel => ThinkingCodes.ElementAtOrDefault(ThinkingIndex);
    internal int ThinkingIndexFor(string? level)
    {
        int index = Array.FindIndex(ThinkingCodes, code => code.Equals(level, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? ThinkingCodes.Length : index;
    }

    public string[] ServiceTiers { get; } = [AppText.Get("Standard"), AppText.Get("FlexOff"), AppText.Get("Priority")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCodex))]
    [NotifyPropertyChangedFor(nameof(ShowModelList))]
    [NotifyPropertyChangedFor(nameof(IsAiStudio))]
    [NotifyPropertyChangedFor(nameof(IsOpenAiCompatible))]
    [NotifyPropertyChangedFor(nameof(ModelCandidates))]
    public partial int ProviderIndex { get; set; }

    public bool IsAiStudio => ProviderIndex == SettingsViewModel.ProviderIndexFor(LlmProvider.AiStudio);
    public bool IsAntigravity => Provider == LlmProvider.Antigravity;
    public bool IsCodex => Provider == LlmProvider.Codex;
    public bool ShowModelList => UsesCliEffort || IsOpenAiCompatible;
    public bool UsesCliEffort => Provider?.UsesSubscription() == true;
    internal LlmProvider? Provider => (uint)ProviderIndex < (uint)SettingsViewModel.ProviderOrder.Length
        ? SettingsViewModel.ProviderOrder[ProviderIndex] : null;
    internal bool ChangingProvider { get; private set; }
    public bool IsOpenAiCompatible => ProviderIndex == SettingsViewModel.ProviderIndexFor(LlmProvider.OpenAiCompatible);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModelCandidates))]
    public partial string[] EndpointModels { get; set; } = [];
    public string[] ModelCandidates => Provider switch
    {
        LlmProvider.Codex => codexModels.Select(m => m.Id).ToArray(),
        LlmProvider.OpenAiCompatible => EndpointModels,
        LlmProvider.Antigravity => antigravityModels,
        LlmProvider.ClaudeCode => claudeCodeModels,
        _ => []
    };
    private string[] antigravityModels = SettingsChecks.AntigravityModelCandidates(null);
    private string[] claudeCodeModels = SettingsChecks.ClaudeCodeModelCandidates(null);
    private CodexModel[] codexModels = [];
    private string[] codexEfforts = [.. CodexSettings.Efforts];
    private string[] codexLevelNames = [.. CodexSettings.Efforts, AppText.Get("Omit")];

    internal void SetAntigravityModels(ModelListStatus? catalog)
    {
        antigravityModels = SettingsChecks.AntigravityModelCandidates(catalog);
        if (IsAntigravity) OnPropertyChanged(nameof(ModelCandidates));
    }

    internal void SetClaudeCodeModels(ModelListStatus? catalog)
    {
        claudeCodeModels = SettingsChecks.ClaudeCodeModelCandidates(catalog);
        if (Provider == LlmProvider.ClaudeCode) OnPropertyChanged(nameof(ModelCandidates));
    }

    internal void SetCodexModels(CodexModel[] models)
    {
        codexModels = models;
        if (!IsCodex) return;
        OnPropertyChanged(nameof(ModelCandidates));
        RefreshCodexEfforts(ThinkingLevel);
    }

    private void RefreshCodexEfforts(string? previous)
    {
        var supported = codexModels.FirstOrDefault(m => m.Id == Model)?.Efforts;
        string[] next = supported is { Length: > 0 } ? supported : [.. CodexSettings.Efforts];
        if (next.SequenceEqual(codexEfforts)) return;
        codexEfforts = next;
        codexLevelNames = [.. next, AppText.Get("Omit")];
        OnPropertyChanged(nameof(ThinkingLevels));
        ThinkingIndex = ThinkingIndexFor(previous);
        OnPropertyChanged(nameof(ThinkingIndex));
    }

    partial void OnModelChanged(string value)
    {
        if (IsCodex && !ChangingProvider) RefreshCodexEfforts(ThinkingLevel);
    }
    [ObservableProperty] public partial string InputPrice { get; set; } = "";
    [ObservableProperty] public partial string OutputPrice { get; set; } = "";
    [ObservableProperty] public partial string CachedInputPrice { get; set; } = "";

    private bool wasCliEffort, wasCodex;
    private string? previousEffort;
    private readonly Dictionary<LlmProvider, string> modelDrafts = [];

    partial void OnProviderIndexChanging(int value)
    {
        ChangingProvider = true;
        wasCliEffort = UsesCliEffort;
        wasCodex = IsCodex;
        previousEffort = ThinkingLevel;
        if (Provider is { } provider && Model.Length > 0) modelDrafts[provider] = Model;
    }
    partial void OnProviderIndexChanged(int value)
    {
        if (!IsAiStudio) ServiceTierIndex = (int)ServiceTier.Standard;
        if (Provider is { } provider && modelDrafts.TryGetValue(provider, out var model)) Model = model;
        else if (IsAntigravity) Model = AntigravitySettings.DefaultModel;
        else if (Provider == LlmProvider.ClaudeCode) Model = ClaudeCodeSettings.DefaultModel;
        else if (IsCodex) Model = CodexSettings.DefaultModel;
        if (IsCodex) RefreshCodexEfforts(previousEffort);
        if (wasCliEffort != UsesCliEffort || wasCodex != IsCodex)
        {
            OnPropertyChanged(nameof(UsesCliEffort));
            OnPropertyChanged(nameof(ThinkingLevels));
            ThinkingIndex = ThinkingIndexFor(previousEffort);
            OnPropertyChanged(nameof(ThinkingIndex));
        }
        ChangingProvider = false;
    }

    [ObservableProperty]
    public partial int ServiceTierIndex { get; set; }
    partial void OnServiceTierIndexChanged(int value)
    {
        if (!IsAiStudio && value > 0) ServiceTierIndex = 0;
    }

    [ObservableProperty]
    public partial string Model { get; set; } = "";

    // WinUI 更换 ItemsSource 时会经双向绑定短暂写入 -1。「不发送」本身有独立的有效索引。
    public int ThinkingIndex
    {
        get;
        set { if (value >= 0) SetProperty(ref field, value); }
    }
}

/// <summary>设置页的一个服务商分组：只在有用途选了它时显示，并列出这些用途。</summary>
public sealed partial class ProviderUse(LlmProvider provider) : ObservableObject
{
    public string Name { get; } = SettingsViewModel.ProviderNames[SettingsViewModel.ProviderIndexFor(provider)];

    [ObservableProperty]
    public partial bool IsUsed { get; private set; }

    /// <summary>「用于翻译、全片分析」，没有用途时为空。</summary>
    [ObservableProperty]
    public partial string UsedFor { get; private set; } = "";

    internal void Update(IEnumerable<LlmRouteRow> routes)
    {
        string[] purposes = routes.Where(r => r.Provider == provider).Select(r => r.Purpose).ToArray();
        IsUsed = purposes.Length > 0;
        UsedFor = IsUsed ? AppText.Format("ProviderUsedFor", string.Join(AppText.Get("ListSeparator"), purposes)) : "";
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    public string[] Themes { get; } = [AppText.Get("Dark"), AppText.Get("Light"), AppText.Get("FollowSystem")];

    [ObservableProperty]
    public partial int ThemeIndex { get; set; }

    public string[] InterfaceLanguages { get; } = [AppText.Get("FollowSystem"), AppText.Get("NativeChinese"), AppText.Get("NativeEnglish")];
    public string[] Sections { get; } = [AppText.Get("Appearance"), AppText.Get("SpeechRecognition"),
        AppText.Get("LanguageModels"), AppText.Get("SegmentationTiming"), AppText.Get("ExternalTools"), AppText.Get("Network")];
    [ObservableProperty]
    public partial int LanguageIndex { get; set; }

    // ---- 语音识别 ----
    [ObservableProperty]
    public partial string OpenRouterKeyRef { get; set; } = "env:OR_API";

    /// <summary>「已从环境变量 OR_API 读取」或错误说明。</summary>
    [ObservableProperty]
    public partial string OpenRouterKeyStatus { get; set; } = "";

    [ObservableProperty]
    public partial string SttModel { get; set; } = "microsoft/mai-transcribe-2.5";

    // ---- 大模型 ----
    internal static readonly LlmProvider[] ProviderOrder = [LlmProvider.OpenRouter, LlmProvider.OpenAiCompatible,
        LlmProvider.AiStudio, LlmProvider.Vertex, LlmProvider.Antigravity, LlmProvider.ClaudeCode, LlmProvider.Codex];
    internal static readonly string[] ProviderNames = [AppText.Get("OpenRouter"), AppText.Get("OpenAICompatible"),
        AppText.Get("AiStudio"), AppText.Get("VertexAi"), AppText.Get("Antigravity"), AppText.Get("ClaudeCode"), AppText.Get("Codex")];
    internal static int ProviderIndexFor(LlmProvider provider) => Array.IndexOf(ProviderOrder, provider);

    internal static readonly string[] ThinkingCodes = ["MINIMAL", "LOW", "MEDIUM", "HIGH"];
    internal static readonly string[] ThinkingLevelNames = [AppText.Get("Minimal"), AppText.Get("Low"), AppText.Get("Medium"), AppText.Get("High"), AppText.Get("Omit")];
    internal static readonly string[] AntigravityThinkingCodes = ["LOW", "MEDIUM", "HIGH", "XHIGH", "MAX"];
    internal static readonly string[] AntigravityThinkingLevelNames = [.. AntigravityThinkingCodes, AppText.Get("Omit")];

    public string[] Providers => ProviderNames;

    public string[] ThinkingLevels => ThinkingLevelNames;

    public ObservableCollection<LlmRouteRow> Routes { get; } = [];

    // 服务商分组跟随路由表：哪个服务商被选中才显示它的设置
    public ProviderUse OpenAiCompatibleUse { get; } = new(LlmProvider.OpenAiCompatible);
    public ProviderUse AiStudioUse { get; } = new(LlmProvider.AiStudio);
    public ProviderUse VertexUse { get; } = new(LlmProvider.Vertex);
    public ProviderUse AntigravityUse { get; } = new(LlmProvider.Antigravity);
    public ProviderUse ClaudeCodeUse { get; } = new(LlmProvider.ClaudeCode);
    public ProviderUse CodexUse { get; } = new(LlmProvider.Codex);

    private void UpdateProviderUse()
    {
        OpenAiCompatibleUse.Update(Routes);
        AiStudioUse.Update(Routes);
        VertexUse.Update(Routes);
        AntigravityUse.Update(Routes);
        ClaudeCodeUse.Update(Routes);
        CodexUse.Update(Routes);
    }

    [ObservableProperty]
    public partial string AiStudioKeyRef { get; set; } = "env:GEMINI_API_KEY";

    [ObservableProperty]
    public partial string AiStudioKeyStatus { get; set; } = "";

    [ObservableProperty]
    public partial string VertexCredentialsPath { get; set; } = "";

    [ObservableProperty]
    public partial string VertexCredentialsStatus { get; set; } = "";

    [ObservableProperty]
    public partial string VertexProjectId { get; set; } = "";

    [ObservableProperty]
    public partial string VertexLocation { get; set; } = "global";

    /// <summary>翻译方式：0 实时，1 批量，2 全片上下文。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBatchTranslation), nameof(IsFullContextTranslation))]
    public partial int TranslationModeIndex { get; set; }

    public bool IsBatchTranslation => TranslationModeIndex == 1;
    public bool IsFullContextTranslation => TranslationModeIndex == 2;

    /// <summary>batch 输入输出的临时位置，形如 gs://桶名/前缀。</summary>
    [ObservableProperty]
    public partial string VertexBatchBucket { get; set; } = "";

    [ObservableProperty]
    public partial bool ProofreadSourceOnly { get; set; } = true;

    [ObservableProperty]
    public partial bool AnalyzeWebSearch { get; set; } = true;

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

}
