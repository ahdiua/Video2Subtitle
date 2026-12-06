using System.Globalization;

namespace Video2Subtitle.Core.Editing;

public static class EditorTime
{
    public static bool TryParse(string text, out long milliseconds)
    {
        milliseconds = 0;
        string[] fields = text.Trim().Split(':');
        if (fields.Length > 3 || !decimal.TryParse(fields[^1], NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal seconds) || fields.Length > 1 && seconds >= 60) return false;
        for (int i = fields.Length - 2, unit = 60; i >= 0; i--, unit *= 60)
        {
            if (!long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out long value) ||
                i > 0 && value >= 60) return false;
            seconds += (decimal)value * unit;
        }
        if (seconds > long.MaxValue / 1000m) return false;
        milliseconds = (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        return true;
    }
}
