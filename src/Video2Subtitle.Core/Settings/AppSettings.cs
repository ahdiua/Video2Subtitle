using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Settings;

public enum LlmProvider { Vertex, OpenRouter, AiStudio, OpenAiCompatible, Antigravity, ClaudeCode, Codex }

public static class LlmProviders
{
    /// <summary>调用本机官方 CLI、用订阅额度的后端：不按次计费，不受费用上限约束。</summary>
    public static bool UsesSubscription(this LlmProvider provider) => provider is LlmProvider.Antigravity or LlmProvider.ClaudeCode or LlmProvider.Codex;
}
public enum ServiceTier { Standard, Flex, Priority }
public enum TranslationMode { Realtime, Batch, FullContext }
public enum PlayerMode { Embedded, External }
public enum InterfaceLanguage { System, SimplifiedChinese, English }
public enum SttProvider { OpenRouter }
public enum SubtitleLayout { TranslationAbove, SourceAbove, TranslationOnly, SourceOnly }

public sealed record LlmRoute(LlmProvider Provider, string Model, string? ThinkingLevel = null, double? Temperature = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ServiceTier ServiceTier = ServiceTier.Standard)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Endpoint
    {
        get;
        init => field = value == null ? null : OpenAiEndpointSettings.Normalize(value);
    }
    public static string Syntax => Messages.LlmRouteSyntaxWithAntigravity;
    // OpenAI 兼容和 OpenRouter 的模型名可以带冒号（qwen3:8b、vendor/model:free），思考强度改用 # 隔开
    public override string ToString() => HashPrefix(Provider) is { } prefix
        ? $"{prefix}:{Model}" + (ThinkingLevel == null ? "" : "#" + ThinkingLevel.ToLowerInvariant())
        : $"{Provider.ToString().ToLowerInvariant()}:{Model}" + (ThinkingLevel == null && ServiceTier == ServiceTier.Standard ? "" :
            ":" + (Provider.UsesSubscription() ? ThinkingLevel?.ToUpperInvariant() : ThinkingLevel))
            + (ServiceTier == ServiceTier.Standard ? "" : ":" + ServiceTier.ToString().ToLowerInvariant());

    private static string? HashPrefix(LlmProvider provider) => provider switch
    {
        LlmProvider.OpenAiCompatible => "openai",
        LlmProvider.OpenRouter => "openrouter",
        _ => null
    };
    public static LlmRoute AnalysisDefault { get; } = new(LlmProvider.Vertex, "gemini-4-argon", "MEDIUM");
    public static LlmRoute SplitDefault { get; } = new(LlmProvider.Vertex, "gemini-3.5-flash-lite", "MINIMAL");
    internal static LlmRoute OpenRouterAnalysis { get; } = new(LlmProvider.OpenRouter, "google/gemini-4-argon", "MEDIUM");
    internal static LlmRoute OpenRouterSplit { get; } = new(LlmProvider.OpenRouter, "google/gemini-3.5-flash-lite", "MINIMAL");

    public void ValidateServiceTier()
    {
        if (!Enum.IsDefined(ServiceTier)) throw new ArgumentException(Messages.ServiceTierMustBeStandardFlexOrPriority);
        if (Provider != LlmProvider.AiStudio && ServiceTier != ServiceTier.Standard)
            throw new ArgumentException(UiCulture.Format(Messages.IsAvailableOnlyWithAIStudio, ServiceTier));
    }

    private static string CliFormat(LlmProvider provider) => provider switch
    {
        LlmProvider.Codex => Messages.CodexRouteFormat,
        LlmProvider.ClaudeCode => Messages.ClaudeCodeRouteFormat,
        _ => Messages.AntigravityRouteFormat
    };

    /// <summary>订阅 CLI 的强度统一为大写。Codex 的可用档位还取决于具体模型。</summary>
    public LlmRoute ValidateCliRoute()
    {
        if (!Provider.UsesSubscription()) return this;
        bool claude = Provider == LlmProvider.ClaudeCode;
        ValidateServiceTier();
        if (string.IsNullOrWhiteSpace(Model)) throw new ArgumentException(CliFormat(Provider));
        if (Provider == LlmProvider.Codex)
        {
            if (Model.StartsWith('-') || Model.Contains(':') || Model.Any(char.IsWhiteSpace) || Model.Any(char.IsControl))
                throw new ArgumentException(Messages.CodexRouteFormat);
            if (ThinkingLevel == null) return this;
            string level = ThinkingLevel.ToUpperInvariant();
            if (!CodexSettings.Efforts.Contains(level)) throw new ArgumentException(Messages.CodexInvalidEffort);
            return level == ThinkingLevel ? this : this with { ThinkingLevel = level };
        }
        if (Model.Contains(':'))
            throw new ArgumentException(claude ? Messages.ClaudeCodeModelCannotContainColon : Messages.AntigravityModelCannotContainColon);
        if (ThinkingLevel == null) return this;
        string effort = ThinkingLevel.ToUpperInvariant();
        if (effort is not ("LOW" or "MEDIUM" or "HIGH" or "XHIGH" or "MAX"))
            throw new ArgumentException(claude ? Messages.ClaudeCodeInvalidEffort : Messages.AntigravityInvalidEffort);
        return effort == ThinkingLevel ? this : this with { ThinkingLevel = effort };
    }

    public static LlmRoute Parse(string value, bool requireLevel = false)
    {
        string[] parts = value.Split(':', StringSplitOptions.TrimEntries);
        LlmProvider? hashed = parts[0].ToLowerInvariant() switch
        {
            "openai" or "openaicompatible" => LlmProvider.OpenAiCompatible,
            "openrouter" => LlmProvider.OpenRouter,
            _ => null
        };
        if (hashed is { } provider)
        {
            string prefix = HashPrefix(provider)!;
            string name = provider == LlmProvider.OpenRouter ? "OpenRouter " : Messages.CompatibleRoutePrefix;
            string format = UiCulture.Format(Messages.TheRouteFormatIsModelEffortSelectMINIMAL, name, prefix);
            string[] fields = parts.Length < 2 ? [""] : value[(value.IndexOf(':') + 1)..].Split('#', 2, StringSplitOptions.TrimEntries);
            if (fields[0].Length == 0) throw new ArgumentException(UiCulture.Format(Messages.EnterTheModelName, name, format));
            string? effort = fields.ElementAtOrDefault(1);
            if (effort == null && requireLevel || effort != null && !IsCompatibleEffort(effort))
                throw new ArgumentException(format);
            // OpenRouter 的模型变体（:free、:nitro 等）不会和强度、档位同名；旧写法 model:LEVEL[:tier] 直接报错，不悄悄当成模型名
            string tail = fields[0][(fields[0].LastIndexOf(':') + 1)..];
            if (provider == LlmProvider.OpenRouter && fields[0].Contains(':') && (IsCompatibleEffort(tail) || TryParseTier(tail, out _)))
                throw new ArgumentException(UiCulture.Format(Messages.UseBeforeOpenRouterReasoningEffortEGOpenrouter, format));
            return new(provider, fields[0], effort?.ToUpperInvariant());
        }
        LlmProvider? cli = parts[0].ToLowerInvariant() switch
        {
            "antigravity" => LlmProvider.Antigravity,
            "claudecode" => LlmProvider.ClaudeCode,
            "codex" => LlmProvider.Codex,
            _ => null
        };
        if (cli is { } subscription)
        {
            if (parts.Length == 4)
                throw new ArgumentException(subscription switch
                {
                    LlmProvider.Codex => Messages.CodexServiceTierUnsupported,
                    LlmProvider.ClaudeCode => Messages.ClaudeCodeServiceTierUnsupported,
                    _ => Messages.AntigravityServiceTierUnsupported
                });
            if (parts.Length is < 2 or > 3 || (requireLevel && parts.Length < 3) || parts.Skip(1).Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException(CliFormat(subscription));
            return new LlmRoute(subscription, parts[1], parts.ElementAtOrDefault(2)).ValidateCliRoute();
        }
        bool omittedEffort = !requireLevel && parts.Length == 4 && parts[2].Length == 0 &&
            parts[0].Equals(nameof(LlmProvider.AiStudio), StringComparison.OrdinalIgnoreCase);
        if (parts.Length is < 2 or > 4 || requireLevel && parts.Length < 3 ||
            parts.Where((_, i) => !omittedEffort || i != 2).Any(string.IsNullOrWhiteSpace) ||
            !Enum.GetNames<LlmProvider>().Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException(UiCulture.Format(Messages.ExpectedRouteFormat, Syntax));
        var tier = ServiceTier.Standard;
        if (parts.Length == 4 && !TryParseTier(parts[3], out tier))
            throw new ArgumentException(Messages.ServiceTierMustBeStandardFlexOrPriority);
        var route = new LlmRoute(Enum.Parse<LlmProvider>(parts[0], true), parts[1], omittedEffort ? null : parts.ElementAtOrDefault(2), ServiceTier: tier);
        route.ValidateServiceTier();
        return route;
    }

    internal static bool TryParseTier(string? value, out ServiceTier tier) =>
        Enum.TryParse(value, true, out tier) && Enum.IsDefined(tier) && tier.ToString().Equals(value, StringComparison.OrdinalIgnoreCase);

    internal static bool IsCompatibleEffort(string level) => level.ToUpperInvariant() is "MINIMAL" or "LOW" or "MEDIUM" or "HIGH";
}

public sealed record SttRoute(SttProvider Provider = SttProvider.OpenRouter, string Model = "microsoft/mai-transcribe-2.5");

public sealed record SegmentationOptions
{
    public long StartLeadMs { get; init; } = 160;
    public int SourceSoftLimit { get; init; } = 16;
    [JsonPropertyName("llmSplitMinLength")]
    public int? SplitMinLengthOverride { get; init; }
    [JsonIgnore]
    public int LlmSplitMinLength { get => SplitMinLengthOverride ?? SourceSoftLimit; init => SplitMinLengthOverride = value; }
    public int SourceHardLimit { get; init; } = 24;
    public int TranslationLimit { get; init; } = 20;
    public bool NormalizeChinesePunctuation { get; init; } = true;
    public long MinDurationMs { get; init; } = 1000;
    public long MaxDurationMs { get; init; } = 7000;
    public int MinGapFrames { get; init; } = 2;
    public long ChainingThresholdMs { get; init; } = 500;
    public double CpsWarningThreshold { get; init; } = 9;
    public long PreSplitPauseMs { get; init; } = 1000;
    public long SentenceEndPauseMs { get; init; } = 250;
    public string TranscribeStyle { get; init; } = "verbatim";
}

public sealed record AppSettings
{
    // 0 深色、1 浅色、2 跟随系统。新安装默认跟随系统；旧设置文件里写明的值照旧生效。
    public int ThemeIndex { get; init; } = 2;
    public InterfaceLanguage InterfaceLanguage { get; init; } = InterfaceLanguage.System;
    public ProxySettings Proxy { get; init; } = new();
    public decimal MaxCostPerRun { get; init; }
    public bool MpvDisableUpscale { get; init; } = true;
    public TranslationMode TranslationMode { get; init; } = TranslationMode.Realtime;
    public TranslationMode SelectTranslationMode(bool batch, bool realtime, bool fullContext = false)
    {
        var mode = TranslationModeOverride(batch, realtime, fullContext) ?? TranslationMode;
        if (!Enum.IsDefined(mode)) throw new ArgumentException(Messages.TranslationModeMustBeRealtimeOrBatch);
        return mode;
    }

    public static TranslationMode? TranslationModeOverride(bool batch, bool realtime, bool fullContext)
    {
        if (batch && realtime || fullContext && (batch || realtime)) throw new ArgumentException(Messages.BatchAndRealtimeAreMutuallyExclusive);
        if (batch) return TranslationMode.Batch;
        if (realtime) return TranslationMode.Realtime;
        return fullContext ? TranslationMode.FullContext : null;
    }

    public TranslationMode ResolveTranslationMode(bool batch, bool realtime, LlmRoute? routeOverride = null, bool fullContext = false)
    {
        var mode = SelectTranslationMode(batch, realtime, fullContext);
        var route = routeOverride ?? Translate;
        route.ValidateServiceTier();
        if (mode == TranslationMode.Batch && route.Provider == LlmProvider.AiStudio)
            throw new ArgumentException(Messages.BatchTranslationRequiresVertexWithAIStudioUse);
        if (mode == TranslationMode.Batch && route.Provider != LlmProvider.Vertex)
            throw new ArgumentException(Messages.BatchTranslationRequiresAVertexRouteChangeThe);
        return mode;
    }
    public string? FfmpegPath { get; init; }
    public string? FfprobePath { get; init; }
    public string? MpvPath { get; init; }
    public string? LibMpvPath { get; init; }
    public PlayerMode PlayerMode { get; init; } = PlayerMode.Embedded;
    public string ProjectsRoot { get; init; } = Path.Combine(SettingsStore.AppDirectory, "projects");
    public SecretRef OpenRouterKeyRef { get; init; } = new("env:OR_API");
    public VertexSettings Vertex { get; init; } = new();
    public AiStudioSettings AiStudio { get; init; } = new();
    public OpenAiEndpointSettings OpenAiCompatible { get; init; } = new();
    public AntigravitySettings Antigravity { get; init; } = new();
    public ClaudeCodeSettings ClaudeCode { get; init; } = new();
    public CodexSettings Codex { get; init; } = new();
    public Dictionary<string, LlmPricing> LlmPricing { get; init; } = Settings.LlmPricing.Defaults();
    public bool LogLlmBodies { get; init; } = true;
    public int LlmMaxConcurrency { get; init; } = 4;
    public LlmRoute Translate { get => OpenAiCompatible.Bind(field); init; } = LlmRoute.OpenRouterAnalysis;
    public LlmRoute Analyze { get => OpenAiCompatible.Bind(field); init; } = LlmRoute.OpenRouterAnalysis;
    public LlmRoute Split { get => OpenAiCompatible.Bind(field); init; } = LlmRoute.OpenRouterSplit;
    public SttRoute Stt { get; init; } = new();
    public SegmentationOptions Anime { get; init; } = new();
    public SegmentationOptions Lecture { get; init; } = new() { SourceSoftLimit = 42, SourceHardLimit = 42,
        TranscribeStyle = "clean", NormalizeChinesePunctuation = false };
    public SubtitleLayout Layout { get; init; } = SubtitleLayout.TranslationAbove;
    public bool ProofreadSourceOnly { get; init; } = true;
    public bool AnalyzeWebSearch { get; init; } = true;
    public string StylePreset { get; init; } = "ass-anime";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NewProjectStyle { get; init; }
}

public sealed record AntigravitySettings
{
    public const string DefaultModel = "gemini-4-hydrogen";
    public string? AgyPath { get; init; }
    public int TimeoutSeconds { get; init; } = 900;
    public int MaxConcurrency { get; init; } = 2;
    public int MaxAttempts { get; init; } = 3;
    public int RetryWaitBudgetSeconds { get; init; } = 300;
    public bool DeleteConversations { get; init; } = true;
    public bool UseTranslationAgent { get; init; } = true;
}

public sealed record CodexSettings
{
    public const string DefaultModel = "gpt-6.2-astra";
    public static IReadOnlyList<string> Efforts { get; } = ["NONE", "MINIMAL", "LOW", "MEDIUM", "HIGH", "XHIGH", "MAX", "ULTRA"];
    public string? CodexPath { get; init; }
    public int TimeoutSeconds { get; init; } = 900;
    public int MaxConcurrency { get; init; } = 1;
    public int MaxAttempts { get; init; } = 2;
    public int RetryWaitBudgetSeconds { get; init; } = 60;
}

/// <summary>本机官方 Claude Code（claude）的无头模式，只用 Claude 订阅额度。</summary>
public sealed record ClaudeCodeSettings
{
    public const string DefaultModel = "sonnet";
    public string? ClaudePath { get; init; }
    public int TimeoutSeconds { get; init; } = 900;
    public int MaxConcurrency { get; init; } = 2;
    public int MaxAttempts { get; init; } = 3;
    public int RetryWaitBudgetSeconds { get; init; } = 300;
}

public sealed record AiStudioSettings
{
    public SecretRef ApiKey { get; init; } = new("env:GEMINI_API_KEY");
    public int FlexTimeoutSeconds { get; init; } = 900;
    public int MaxAttempts { get; init; } = 5;
    public int RetryWaitBudgetSeconds { get; init; } = 300;
}

public sealed record VertexSettings
{
    public string? CredentialsPath { get; init; }
    public string? ProjectId { get; init; }
    public string Location { get; init; } = "global";
    // 2026-12-06 Standard PayGo 实测：两种 Gemini 4 均在 eu 成功，us 均耗尽重试。
    public string[] FallbackLocations { get; init; } = ["eu"];
    public int RateLimitMaxAttempts { get; init; } = 8;
    public int PreferredFallbackMinutes { get; init; } = 0;
    public string? BatchBucket { get; init; }
    public string BatchLocation { get; init; } = "global";
    public int BatchPollSeconds { get; init; } = 60;
    public int RetryWaitBudgetSeconds { get; init; } = 180;
    public string? ResolveCredentialsPath() => string.IsNullOrWhiteSpace(CredentialsPath)
        ? Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS") : CredentialsPath;
}
