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
}
