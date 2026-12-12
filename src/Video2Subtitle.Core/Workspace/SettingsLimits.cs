using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed record SettingsLimits(double SourceSoftLimit, double SourceHardLimit, double TranslationLimit,
    double MinDurationSec, double MaxDurationSec, double CpsWarning, double MaxCostPerRun)
{
    public string SourceSoftLimitError => Range(SourceSoftLimit, 4, 60, true);
    public string SourceHardLimitError => SourceSoftLimit > SourceHardLimit ? Messages.TheHardLimitMustBeAtLeastThe : Range(SourceHardLimit, 4, 80, true);
    public string TranslationLimitError => Range(TranslationLimit, 6, 60, true);
    public string MinDurationSecError => Range(MinDurationSec, .3, 5);
    public string MaxDurationSecError => MaxDurationSec < MinDurationSec ? Messages.MaximumDurationMustBeAtLeastTheMinimum : Range(MaxDurationSec, 2, 15);
    public string CpsWarningError => Range(CpsWarning, 3, 30);
    public string MaxCostPerRunError => !double.IsFinite(MaxCostPerRun) || MaxCostPerRun < 0 || MaxCostPerRun >= (double)decimal.MaxValue
        ? Messages.EnterANonnegativeDollarAmountUseForUnlimited : "";

    private static string Range(double value, double min, double max, bool integer = false) =>
        double.IsFinite(value) && value >= min && value <= max && (!integer || Math.Truncate(value) == value) ? "" :
        UiCulture.Format(Messages.ValueOutOfRange, min, max, (integer ? Messages.AnInteger : Messages.ANumber));

    public static string OpenAiTimeoutError(double seconds) => Range(seconds, 1, 86400, true);
    public static string OpenAiConcurrencyError(double count) => Range(count, 1, 64, true);
    public static string AntigravityTimeoutError(double seconds) => Range(seconds, 1, 86400, true);
    public static string AntigravityConcurrencyError(double count) => Range(count, 1, 64, true);

    internal static void ValidateAntigravity(AntigravitySettings settings) => ValidateCli(Messages.AntigravitySettingInvalid,
        settings.TimeoutSeconds, settings.MaxConcurrency, settings.MaxAttempts, settings.RetryWaitBudgetSeconds);

    internal static void ValidateCodex(CodexSettings settings) => ValidateCli(Messages.CodexSettingInvalid,
        settings.TimeoutSeconds, settings.MaxConcurrency, settings.MaxAttempts, settings.RetryWaitBudgetSeconds);

    internal static void ValidateClaudeCode(ClaudeCodeSettings settings) => ValidateCli(Messages.ClaudeCodeSettingInvalid,
        settings.TimeoutSeconds, settings.MaxConcurrency, settings.MaxAttempts, settings.RetryWaitBudgetSeconds);

    // 订阅 CLI 共用的范围：超时与并发同设置页，重试次数与等待预算只在 settings.json 里改。
    private static void ValidateCli(string format, int timeoutSeconds, int maxConcurrency, int maxAttempts, int retryWaitBudgetSeconds)
    {
        (string Name, string Error)[] errors =
        [
            ("timeoutSeconds", AntigravityTimeoutError(timeoutSeconds)),
            ("maxConcurrency", AntigravityConcurrencyError(maxConcurrency)),
            ("maxAttempts", Range(maxAttempts, 1, 64, true)),
            ("retryWaitBudgetSeconds", Range(retryWaitBudgetSeconds, 0, 86400, true))
        ];
        foreach (var (name, error) in errors)
            if (error.Length > 0) throw new ArgumentException(UiCulture.Format(format, name, error));
    }
}
