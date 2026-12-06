using System.Text;

namespace Video2Subtitle.Core.Text;

public static class TextMetrics
{
    internal static bool IsHan(Rune r) => r.Value is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or
        >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x3347F;

    /// <summary>文本中含汉字、假名或韩文字母时返回 true，按 Unicode 码点判断。</summary>
    public static bool IsCjk(string text) => text.EnumerateRunes().Any(r => r.Value is
        >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or
        >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x3347F or
        >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F or
        >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xAC00 and <= 0xD7AF);
}
