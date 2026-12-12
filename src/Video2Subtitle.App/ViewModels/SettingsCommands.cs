using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Services;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Players;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class SettingsViewModel
{
    private readonly WorkspaceSettings? service;
    private readonly ConnectionTester? tester;
    private readonly NetworkProxy? proxy;
    private CancellationTokenSource? checks;
    private CancellationTokenSource? connectionCheck;
    private int connectionVersion;
    public string[] ProxyModes { get; } = [AppText.Get("FollowSystem"), AppText.Get("ProxyNone"),
        AppText.Get("ProxyHttp"), AppText.Get("ProxySocks5")];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProxyAddressEnabled))]
    public partial int ProxyModeIndex { get; set; }
    [ObservableProperty] public partial string ProxyAddress { get; set; } = "";
    public bool ProxyAddressEnabled => (ProxyMode)ProxyModeIndex is ProxyMode.Http or ProxyMode.Socks5;
    [ObservableProperty] public partial string ProxyStatus { get; private set; } = "";
    public string[] PlayerModes { get; } = [AppText.Get("EmbeddedReviewMode"), AppText.Get("ExternalMpvWindow")];
    public string PlayerModeDescription => AppText.Get("EmbeddedModeLoadsTheVideoInReviewIf");
    [ObservableProperty] public partial int PlayerModeIndex { get; set; }
    [ObservableProperty] public partial string LibMpvPath { get; set; } = "";
    [ObservableProperty] public partial string LibMpvStatus { get; set; } = "";
    [ObservableProperty] public partial string FfprobePath { get; set; } = "";
    [ObservableProperty] public partial string FfprobeStatus { get; set; } = "";
    [ObservableProperty] public partial string ProjectsRootStatus { get; set; } = "";
    [ObservableProperty] public partial double MaxCostPerRun { get; set; }
    [ObservableProperty] public partial bool IsTesting { get; set; }
    [ObservableProperty] public partial string TranslationModeError { get; set; } = "";
    [ObservableProperty] public partial string MaxCostPerRunError { get; set; } = "";
    [ObservableProperty] public partial string SourceSoftLimitError { get; set; } = "";
    [ObservableProperty] public partial string SourceHardLimitError { get; set; } = "";
    [ObservableProperty] public partial string TranslationLimitError { get; set; } = "";
    [ObservableProperty] public partial string MinDurationSecError { get; set; } = "";
    [ObservableProperty] public partial string MaxDurationSecError { get; set; } = "";
    [ObservableProperty] public partial string CpsWarningError { get; set; } = "";
    [ObservableProperty] public partial string RouteError { get; set; } = "";
    [ObservableProperty] public partial string SttModelError { get; set; } = "";

    public SettingsViewModel()
    {
        Routes.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null)
                foreach (LlmRouteRow row in e.NewItems)
                    row.PropertyChanged += (_, p) => { if (p.PropertyName == nameof(LlmRouteRow.ProviderIndex)) UpdateProviderUse(); };
            UpdateProviderUse();
        };
    }

    internal SettingsViewModel(WorkspaceSettings service, ConnectionTester tester, NetworkProxy proxy) : this()
    {
        (this.service, this.tester, this.proxy) = (service, tester, proxy);
        var s = service.Current;
        ProxyModeIndex = (int)s.Proxy.Mode;
        ProxyAddress = s.Proxy.Address ?? "";
        ProxyStatus = proxy.Describe(NetworkProxy.AiStudioAddress);
        ThemeIndex = s.ThemeIndex;
        LanguageIndex = (int)s.InterfaceLanguage;
        OpenRouterKeyRef = s.OpenRouterKeyRef.Reference ?? "";
        AiStudioKeyRef = s.AiStudio.ApiKey.Reference ?? "";
        OpenAiBaseUrl = s.OpenAiCompatible.BaseUrl;
        displayedEndpoint = s.OpenAiCompatible.Identity;
        OpenAiKeyRef = s.OpenAiCompatible.CurrentKey.Reference ?? "";
        OpenAiEndpointError = s.OpenAiCompatible.BaseUrlError ?? "";
        OpenAiFormatIndex = (int)s.OpenAiCompatible.StructuredOutput;
        OpenAiTimeoutSeconds = s.OpenAiCompatible.TimeoutSeconds;
        OpenAiMaxConcurrency = s.OpenAiCompatible.MaxConcurrency;
        AgyPath = s.Antigravity.AgyPath ?? "";
        AgyTimeoutSeconds = s.Antigravity.TimeoutSeconds;
        AgyMaxConcurrency = s.Antigravity.MaxConcurrency;
        AgyDeleteConversations = s.Antigravity.DeleteConversations;
        AgyUseTranslationAgent = s.Antigravity.UseTranslationAgent;
        CodexPath = s.Codex.CodexPath ?? "";
        CodexTimeoutSeconds = s.Codex.TimeoutSeconds;
        CodexMaxConcurrency = s.Codex.MaxConcurrency;
        ClaudePath = s.ClaudeCode.ClaudePath ?? "";
        ClaudeTimeoutSeconds = s.ClaudeCode.TimeoutSeconds;
        ClaudeMaxConcurrency = s.ClaudeCode.MaxConcurrency;
        SttModel = s.Stt.Model;
        VertexCredentialsPath = s.Vertex.CredentialsPath ?? "";
        VertexProjectId = s.Vertex.ProjectId ?? "";
        VertexLocation = s.Vertex.Location;
        VertexBatchBucket = s.Vertex.BatchBucket ?? "";
        TranslationModeIndex = (int)s.TranslationMode;
        ProofreadSourceOnly = s.ProofreadSourceOnly;
        AnalyzeWebSearch = s.AnalyzeWebSearch;
        FfmpegPath = s.FfmpegPath ?? "";
        FfprobePath = s.FfprobePath ?? "";
        PlayerModeIndex = (int)s.PlayerMode;
        LibMpvPath = s.LibMpvPath ?? "";
        MpvPath = s.MpvPath ?? "";
        MpvDisableUpscale = s.MpvDisableUpscale;
        ProjectsRoot = s.ProjectsRoot;
        MaxCostPerRun = (double)s.MaxCostPerRun;
        var a = s.Anime;
        SourceSoftLimit = a.SourceSoftLimit;
        SourceHardLimit = a.SourceHardLimit;
        TranslationLimit = a.TranslationLimit;
        MinDurationSec = a.MinDurationMs / 1000d;
        MaxDurationSec = a.MaxDurationMs / 1000d;
        CpsWarning = a.CpsWarningThreshold;
        UseFansubPunctuation = a.NormalizeChinesePunctuation;
        AddRoute(AppText.Get("Translate"), AppText.Get("TranslateDialogueInBatches"), s.Translate);
        AddRoute(AppText.Get("AnalysisAndNotes"), AppText.Get("GenerateTheSynopsisCharactersAndGlossary"), s.Analyze);
        AddRoute(AppText.Get("Segment"), AppText.Get("ChooseWhereToSplitCues"), s.Split);
        RefreshCliAvailability();
        PropertyChanged += FieldChanged;
        void AddRoute(string purpose, string description, LlmRoute route)
        {
            var row = new LlmRouteRow { Purpose = purpose, Description = description, ProviderIndex = ProviderIndexFor(route.Provider),
                Model = route.Model, ServiceTierIndex = (int)route.ServiceTier };
            row.ThinkingIndex = row.ThinkingIndexFor(route.ThinkingLevel);
            LoadPrices(row, s.OpenAiCompatible);
            Routes.Add(row);
            row.PropertyChanged += (_, e) => RouteChanged(row, e.PropertyName);
        }
    }

    internal async Task InitializeAsync()
    {
        if (service == null) return;
        ValidateMode(service.Current);
        UpdateEndpointStatus(service.Current.OpenAiCompatible);
        await Task.WhenAll(RefreshChecksAsync(), SettingsChecks.UsesAntigravity(service.Current)
            ? CheckAntigravityAsync(CancellationToken.None) : Task.CompletedTask, SettingsChecks.UsesClaudeCode(service.Current)
            ? CheckClaudeCodeAsync(CancellationToken.None) : Task.CompletedTask, CheckCodexAsync(CancellationToken.None));
    }

    /// <summary>在进入设置页和修改路径时只查本机 CLI 文件。</summary>
    internal void RefreshCliAvailability()
    {
        if (service == null) return;
        var settings = service.Current with
        {
            Antigravity = ReadAntigravity(service.Current.Antigravity), ClaudeCode = ReadClaudeCode(service.Current.ClaudeCode),
            Codex = ReadCodex(service.Current.Codex)
        };
        bool antigravity = SettingsChecks.AntigravityInstalled(settings), claudeCode = SettingsChecks.ClaudeCodeInstalled(settings);
        bool codex = SettingsChecks.CodexInstalled(settings);
        foreach (var row in Routes)
            (row.AntigravityAvailable, row.ClaudeCodeAvailable, row.CodexAvailable) = (antigravity, claudeCode, codex);
    }

    private async void FieldChanged(object? sender, PropertyChangedEventArgs args)
    {
        string? name = args.PropertyName;
        if (syncingEndpointFields || name == null || name.EndsWith("Error") || name.EndsWith("Status") ||
            name is nameof(IsTesting) or nameof(IsBatchTranslation) or nameof(IsFullContextTranslation) or nameof(ProxyAddressEnabled)) return;
        if (name is nameof(ProxyModeIndex) or nameof(ProxyAddress))
        {
            if (ApplyProxy()) await TestConnectionsAsync(CancellationToken.None);
            return;
        }
        if (name is nameof(OpenAiBaseUrl) or nameof(OpenAiKeyRef))
        {
            ++modelListVersion;
            DisplayModels([]);
            OpenAiConnectionStatus = "";
        }
        SaveFields();
        if (name is nameof(OpenRouterKeyRef) or nameof(AiStudioKeyRef) or nameof(VertexCredentialsPath) or nameof(VertexProjectId)
            or nameof(FfmpegPath) or nameof(FfprobePath) or nameof(MpvPath) or nameof(LibMpvPath) or nameof(ProjectsRoot))
            await RefreshChecksAsync();
    }

    private bool ApplyProxy()
    {
        if (service == null || service.IsClosing || ProxyModeIndex < 0) return false;
        var previous = service.Current.Proxy;
        // 禁用地址框时沿用上次提交的地址，不保存尚未通过校验的草稿。
        var draft = new ProxySettings((ProxyMode)ProxyModeIndex, ProxyAddressEnabled ? ProxyAddress : previous.Address);
        ProxySettings next;
        try { next = draft.Normalize(); }
        catch (ArgumentException ex)
        {
            // 草稿无效时仍按上次的有效配置联网，状态里写明，避免误以为新代理已生效。
            ProxyStatus = AppText.Format("ProxyDraftNotApplied", ex.Message, proxy!.Describe(NetworkProxy.AiStudioAddress));
            return false;
        }
        bool changed = previous != next;
        if (changed)
        {
            service.Update(service.Current with { Proxy = next }, service.RunError);
            ++modelListVersion;
            DisplayModels([]);
        }
        ProxyStatus = proxy!.Describe(NetworkProxy.AiStudioAddress);
        // 规范化回显触发的第二次通知会看到相同快照，不会重复检查。
        ProxyAddress = next.Address;
        return changed;
    }

    private void ValidateMode(AppSettings proposed)
    {
        try { proposed.ResolveTranslationMode(false, false); TranslationModeError = ""; }
        catch (ArgumentException ex)
        {
            TranslationModeError = proposed.TranslationMode != TranslationMode.Batch ? ex.Message :
                proposed.Translate.Provider == LlmProvider.AiStudio ? AppText.Get("BatchTranslationRequiresVertexSwitchToRealTime") :
                AppText.Get("BatchTranslationRequiresAVertexTranslationRoute");
        }
    }

    private static string? Optional(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private void SaveFields()
    {
        if (service!.IsClosing) return;
        var s = service.Current;
        var limits = new SettingsLimits(SourceSoftLimit, SourceHardLimit, TranslationLimit, MinDurationSec, MaxDurationSec, CpsWarning, MaxCostPerRun);
        SourceSoftLimitError = limits.SourceSoftLimitError;
        SourceHardLimitError = limits.SourceHardLimitError;
        TranslationLimitError = limits.TranslationLimitError;
        MinDurationSecError = limits.MinDurationSecError;
        MaxDurationSecError = limits.MaxDurationSecError;
        CpsWarningError = limits.CpsWarningError;
        MaxCostPerRunError = limits.MaxCostPerRunError;
        SttModelError = string.IsNullOrWhiteSpace(SttModel) ? AppText.Get("EnterTheSpeechModelID") : "";
        RouteError = "";
        LlmRoute Route(LlmRouteRow row, LlmRoute original)
        {
            if ((uint)row.ProviderIndex >= ProviderNames.Length || (uint)row.ServiceTierIndex >= row.ServiceTiers.Length ||
                row.ThinkingIndex < -1 || row.ThinkingIndex >= row.ThinkingLevels.Length || string.IsNullOrWhiteSpace(row.Model))
            {
                RouteError = AppText.Format("CheckTheProviderModelAndServiceTierFor", row.Purpose);
                return original;
            }
            if (row.UsesCliEffort && row.Model.Contains(':'))
            {
                RouteError = AppText.Format("SettingsAgyModelCannotContainColon", row.Purpose);
                return original;
            }
            return original with { Provider = ProviderOrder[row.ProviderIndex], Model = row.Model.Trim(),
                ThinkingLevel = row.ThinkingLevel,
                ServiceTier = row.IsAiStudio ? (ServiceTier)row.ServiceTierIndex : ServiceTier.Standard };
        }
        var anime = s.Anime;
        bool lengths = SourceSoftLimitError == "" && SourceHardLimitError == "";
        bool durations = MinDurationSecError == "" && MaxDurationSecError == "";
        var proposed = s with
        {
            ThemeIndex = ThemeIndex is >= 0 and <= 2 ? ThemeIndex : s.ThemeIndex,
            InterfaceLanguage = LanguageIndex is >= 0 and <= 2 ? (InterfaceLanguage)LanguageIndex : s.InterfaceLanguage,
            Stt = SttModelError == "" ? s.Stt with { Model = SttModel.Trim() } : s.Stt,
            OpenRouterKeyRef = OpenRouterKeyRef == s.OpenRouterKeyRef.Reference ? s.OpenRouterKeyRef : SettingsChecks.KeyReference(OpenRouterKeyRef),
            AiStudio = s.AiStudio with { ApiKey = AiStudioKeyRef == s.AiStudio.ApiKey.Reference ? s.AiStudio.ApiKey : SettingsChecks.KeyReference(AiStudioKeyRef) },
            Antigravity = ReadAntigravity(s.Antigravity),
            ClaudeCode = ReadClaudeCode(s.ClaudeCode),
            Codex = ReadCodex(s.Codex),
            Vertex = s.Vertex with { CredentialsPath = Optional(VertexCredentialsPath), ProjectId = Optional(VertexProjectId),
                Location = Optional(VertexLocation) ?? "global", BatchBucket = Optional(VertexBatchBucket) },
            Translate = Route(Routes[0], s.Translate), Analyze = Route(Routes[1], s.Analyze), Split = Route(Routes[2], s.Split),
            TranslationMode = Enum.IsDefined((TranslationMode)TranslationModeIndex) ? (TranslationMode)TranslationModeIndex : s.TranslationMode,
            ProofreadSourceOnly = ProofreadSourceOnly,
            AnalyzeWebSearch = AnalyzeWebSearch,
            Anime = anime with { SourceSoftLimit = lengths ? (int)SourceSoftLimit : anime.SourceSoftLimit,
                SourceHardLimit = lengths ? (int)SourceHardLimit : anime.SourceHardLimit,
                MinDurationMs = durations ? (long)Math.Round(MinDurationSec * 1000) : anime.MinDurationMs,
                MaxDurationMs = durations ? (long)Math.Round(MaxDurationSec * 1000) : anime.MaxDurationMs,
                TranslationLimit = TranslationLimitError == "" ? (int)TranslationLimit : anime.TranslationLimit,
                CpsWarningThreshold = CpsWarningError == "" ? CpsWarning : anime.CpsWarningThreshold,
                NormalizeChinesePunctuation = UseFansubPunctuation },
            FfmpegPath = Optional(FfmpegPath), FfprobePath = Optional(FfprobePath), MpvPath = Optional(MpvPath),
            PlayerMode = PlayerModeIndex is 0 or 1 ? (PlayerMode)PlayerModeIndex : s.PlayerMode,
            LibMpvPath = Optional(LibMpvPath),
            MpvDisableUpscale = MpvDisableUpscale, ProjectsRoot = Optional(ProjectsRoot) ?? s.ProjectsRoot,
            MaxCostPerRun = MaxCostPerRunError == "" ? (decimal)MaxCostPerRun : s.MaxCostPerRun
        };
        ValidateMode(proposed);
        if (TranslationModeError != "") proposed = proposed with { Translate = s.Translate, TranslationMode = s.TranslationMode };
        try
        {
            var endpoint = ReadEndpoint(s.OpenAiCompatible);
            proposed = proposed with { OpenAiCompatible = endpoint };
            UpdateEndpointStatus(endpoint);
            OpenAiEndpointError = endpoint.BaseUrlError ?? "";
        }
        catch (ArgumentException ex)
        {
            OpenAiEndpointError = ex.Message;
            service.Update(s with { InterfaceLanguage = proposed.InterfaceLanguage }, OpenAiEndpointError);
            return;
        }
        string[] errors = [TranslationModeError, MaxCostPerRunError, SttModelError, RouteError, SourceSoftLimitError,
            SourceHardLimitError, TranslationLimitError, MinDurationSecError, MaxDurationSecError, CpsWarningError,
            AntigravityUse.IsUsed ? AntigravityTimeoutError : "", AntigravityUse.IsUsed ? AntigravityConcurrencyError : "",
            ClaudeCodeUse.IsUsed ? ClaudeCodeTimeoutError : "", ClaudeCodeUse.IsUsed ? ClaudeCodeConcurrencyError : "",
            CodexUse.IsUsed ? CodexTimeoutError : "", CodexUse.IsUsed ? CodexConcurrencyError : ""];
        service.Update(proposed, errors.FirstOrDefault(e => e.Length > 0) ?? "");
    }

    private async Task RefreshChecksAsync()
    {
        ++connectionVersion;
        checks?.Cancel();
        using var source = new CancellationTokenSource();
        checks = source;
        var s = service!.Current;
        try
        {
            OpenRouterKeyStatus = SettingsChecks.Key(s.OpenRouterKeyRef);
            AiStudioKeyStatus = SettingsChecks.Key(s.AiStudio.ApiKey);
            await Task.Delay(200, source.Token);
            var library = await Task.Run(() => LibMpv.Probe(s), source.Token);
            source.Token.ThrowIfCancellationRequested();
            LibMpvStatus = library.Message;
            var account = await SettingsChecks.AccountAsync(s.Vertex, source.Token);
            var tools = await Task.Run(() => SettingsChecks.ToolsAsync(s, source.Token), source.Token);
            var root = ProjectsRoot;
            var writable = await Task.Run(() => SettingsChecks.ProjectsDirectory(root), source.Token);
            source.Token.ThrowIfCancellationRequested();
            VertexCredentialsStatus = account.Message;
            foreach (var tool in tools.Tools)
            {
                string status = SettingsChecks.Tool(tool);
                switch (tool.Name) { case "ffmpeg": FfmpegStatus = status; break; case "ffprobe": FfprobeStatus = status; break; case "mpv": MpvStatus = status; break; }
            }
            ProjectsRootStatus = writable;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally { if (ReferenceEquals(checks, source)) checks = null; }
    }

    [RelayCommand]
    private async Task TestConnectionsAsync(CancellationToken ct)
    {
        if (service == null) return;
        connectionCheck?.Cancel();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectionCheck = source;
        IsTesting = true;
        checks?.Cancel();
        int version = ++connectionVersion;
        try
        {
            var s = service.Current;
            var test = tester!.TestAsync(s, source.Token);
            await Task.WhenAll(test, CheckAntigravityAsync(source.Token), CheckClaudeCodeAsync(source.Token), CheckCodexAsync(source.Token));
            var result = await test;
            if (version == connectionVersion)
                (OpenRouterKeyStatus, AiStudioKeyStatus, VertexCredentialsStatus) = (result.OpenRouter, result.AiStudio, result.Vertex);
            if (version == connectionVersion && (Routes.Any(row => row.IsOpenAiCompatible) || OpenAiConnectionStatus.Length > 0))
                await FetchOpenAiModelsAsync(source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(connectionCheck, source)) { connectionCheck = null; IsTesting = false; }
        }
    }

    [RelayCommand] private void SaveOpenRouterKey(string? key) => StoreKey(key, false);
    [RelayCommand] private void SaveAiStudioKey(string? key) => StoreKey(key, true);
    private void StoreKey(string? key, bool google)
    {
        if (service == null) return;
        if (string.IsNullOrWhiteSpace(key))
        {
            if (google) AiStudioKeyStatus = AppText.Get("EnterTheAPIKeyInThePasswordBox");
            else OpenRouterKeyStatus = AppText.Get("EnterTheAPIKeyInThePasswordBox");
            return;
        }
        string reference = SecretRef.Protect(key).Reference!;
        if (google) AiStudioKeyRef = reference;
        else OpenRouterKeyRef = reference;
    }
    [RelayCommand] private void UseEnvOpenRouterKey() => OpenRouterKeyRef = "env:OR_API";
    [RelayCommand] private void UseEnvAiStudioKey() => AiStudioKeyRef = "env:GEMINI_API_KEY";
    [RelayCommand] private async Task BrowseCredentialsAsync() { if (service != null && await DesktopDialogs.FileAsync(".json") is { } path) VertexCredentialsPath = path; }
    [RelayCommand] private async Task BrowseLibMpvAsync() { if (service != null && await DesktopDialogs.FileAsync(".dll", ".exe") is { } path) LibMpvPath = path; }
    [RelayCommand] private async Task BrowseMpvAsync() { if (service != null && await DesktopDialogs.FileAsync(".exe") is { } path) MpvPath = path; }
    [RelayCommand] private async Task BrowseFfmpegAsync() { if (service != null && await DesktopDialogs.FileAsync(".exe") is { } path) FfmpegPath = path; }
    [RelayCommand] private async Task BrowseFfprobeAsync() { if (service != null && await DesktopDialogs.FileAsync(".exe") is { } path) FfprobePath = path; }
    [RelayCommand] private async Task BrowseProjectsRootAsync() { if (service != null && await DesktopDialogs.FolderAsync() is { } path) ProjectsRoot = path; }
}
