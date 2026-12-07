using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Segmentation;

internal enum BoundaryQuality { Sentence, Comma, Pause, Word, Character }

internal sealed partial class WordBreaker(Action<string>? log = null, bool useIcu = true)
{
    private bool enabled = useIcu;
    private bool warned;
    private static readonly string[] Particles = ["は", "が", "を", "に", "へ", "と", "で", "も", "から", "まで", "より", "ので", "けど", "なら", "って", "には", "では"];
    private static readonly string[] PrefixWords = ["和", "及", "与", "但", "而", "或", "因", "我", "你", "他", "她", "它", "咱", "您", "这", "那", "哪"];
    private static readonly string[] SuffixWords = ["的", "了", "着", "过", "吗", "呢", "吧", "啊", "呀", "嘛", "啦"];

    internal BoundaryQuality[] Classify(SplitGroup group, Token[] tokens)
    {
        var boundaries = new HashSet<int>();
        if (Core.Text.TextMetrics.IsCjk(group.Text))
        {
            try
            {
                if (enabled) boundaries = IcuWords(group.Text);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
            {
                enabled = false;
            }
            if (!enabled && !warned)
            {
                (log ?? Console.Error.WriteLine)(Messages.ICUWordSegmentationIsUnavailableUsingParticleAnd);
                warned = true;
            }
        }
        var result = new BoundaryQuality[group.Offsets.Length];
        for (int i = 1; i < result.Length - 1; i++)
        {
            var prev = tokens[group.Span.Start + i - 1];
            var next = tokens[group.Span.Start + i];
            int offset = group.Offsets[i];
            var a = prev.Text.EnumerateRunes().Last();
            var b = next.Text.EnumerateRunes().First();
            result[i] = PreSplitter.SentenceEnd(prev) ? BoundaryQuality.Sentence :
                prev.PunctAfter.IndexOfAny(['、', '，', ',', '；', ';', '：', ':']) >= 0 ? BoundaryQuality.Comma :
                PreSplitter.Gap(prev, next) >= 300 ? BoundaryQuality.Pause :
                boundaries.Contains(offset) || !prev.IsCjk && !next.IsCjk ||
                Kana(a) && Han(b) || Han(a) && Kana(b) ||
                PrefixWords.Contains(next.Text) || SuffixWords.Contains(prev.Text) ||
                Particles.Any(p => group.Text.AsSpan(0, offset).EndsWith(p, StringComparison.Ordinal))
                ? BoundaryQuality.Word : BoundaryQuality.Character;
        }
        return result;
    }

    private static bool Kana(Rune r) => r.Value is >= 0x3040 and <= 0x30ff;
    private static bool Han(Rune r) => r.Value is >= 0x3400 and <= 0x9fff or >= 0x20000 and <= 0x3347f;

    // ICU 在迭代期间持有文本指针，固定到 close 返回为止。
    internal static HashSet<int> IcuWords(string text)
    {
        var pin = GCHandle.Alloc(text, GCHandleType.Pinned);
        IntPtr iterator = IntPtr.Zero;
        try
        {
            int status = 0;
            iterator = ubrk_open(1, "ja", pin.AddrOfPinnedObject(), text.Length, ref status);
            if (iterator == IntPtr.Zero || status > 0) throw new InvalidOperationException(Messages.ICUCouldNotOpenTheJapaneseDictionary);
            var offsets = new HashSet<int>();
            for (int i = ubrk_first(iterator); i != -1; i = ubrk_next(iterator)) offsets.Add(i);
            return offsets;
        }
        finally
        {
            if (iterator != IntPtr.Zero) ubrk_close(iterator);
            pin.Free();
        }
    }

    [LibraryImport("icu.dll", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr ubrk_open(int type, string locale, IntPtr text, int length, ref int status);
    [LibraryImport("icu.dll")] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ubrk_first(IntPtr iterator);
    [LibraryImport("icu.dll")] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ubrk_next(IntPtr iterator);
    [LibraryImport("icu.dll")] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void ubrk_close(IntPtr iterator);
}
