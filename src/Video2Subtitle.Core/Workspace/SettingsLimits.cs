namespace Video2Subtitle.Core.Workspace;

public sealed record SettingsLimits(double SourceSoftLimit, double SourceHardLimit, double TranslationLimit,
    double MinDurationSec, double MaxDurationSec, double CpsWarning, double MaxCostPerRun)
{
    public string SourceSoftLimitError => Range(SourceSoftLimit, 4, 60, true);
    public string SourceHardLimitError => SourceSoftLimit > SourceHardLimit ? "硬上限不能小于软上限。" : Range(SourceHardLimit, 4, 80, true);
    public string TranslationLimitError => Range(TranslationLimit, 6, 60, true);
    public string MinDurationSecError => Range(MinDurationSec, .3, 5);
    public string MaxDurationSecError => MaxDurationSec < MinDurationSec ? "最长时长不能小于最短时长。" : Range(MaxDurationSec, 2, 15);
    public string CpsWarningError => Range(CpsWarning, 3, 30);
    public string MaxCostPerRunError => !double.IsFinite(MaxCostPerRun) || MaxCostPerRun < 0 || MaxCostPerRun >= (double)decimal.MaxValue
        ? "请输入可表示的非负美元金额，0 表示不限。" : "";

    private static string Range(double value, double min, double max, bool integer = false) =>
        double.IsFinite(value) && value >= min && value <= max && (!integer || Math.Truncate(value) == value) ? "" :
        $"请输入 {min} 到 {max} 之间的{(integer ? "整数" : "数值")}。";

    public static string OpenAiTimeoutError(double seconds) => Range(seconds, 1, 86400, true);
    public static string OpenAiConcurrencyError(double count) => Range(count, 1, 64, true);
}
