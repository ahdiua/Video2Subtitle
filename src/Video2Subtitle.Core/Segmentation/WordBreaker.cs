using System.Runtime.InteropServices;
using System.Text;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Segmentation;

internal enum BoundaryQuality { Sentence, Comma, Pause, Word, Character }

internal sealed class WordBreaker(Action<string>? log = null, bool useIcu = true)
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

    internal static bool IcuAvailable => Icu.Load();

    // ICU 在迭代期间持有文本指针，固定到 close 返回为止。
    internal static unsafe HashSet<int> IcuWords(string text)
    {
        if (!Icu.Load()) throw new DllNotFoundException("ICU");
        byte* locale = stackalloc byte[] { (byte)'j', (byte)'a', 0 };
        nint iterator = 0;
        fixed (char* chars = text)
        {
            try
            {
                int status = 0;
                iterator = Icu.Open(1, locale, chars, text.Length, &status); // UBRK_WORD
                if (iterator == 0 || status > 0) throw new InvalidOperationException(Messages.ICUCouldNotOpenTheJapaneseDictionary);
                var offsets = new HashSet<int>();
                for (int i = Icu.First(iterator); i != -1; i = Icu.Next(iterator)) offsets.Add(i);
                return offsets;
            }
            finally
            {
                if (iterator != 0) Icu.Close(iterator);
            }
        }
    }

    // 用系统自带的 ICU：Windows 的 System32\icu.dll，macOS 的 libicucore；Linux 用发行版的 libicuuc，
    // 导出名通常带主版本后缀（ubrk_open_78），按版本从高到低探测。只加载一次，失败后不再重试。
    private static unsafe class Icu
    {
        private static readonly object gate = new();
        private static int state; // 0 未加载，1 可用，-1 不可用
        internal static delegate* unmanaged[Cdecl]<int, byte*, char*, int, int*, nint> Open;
        internal static delegate* unmanaged[Cdecl]<nint, int> First;
        internal static delegate* unmanaged[Cdecl]<nint, int> Next;
        internal static delegate* unmanaged[Cdecl]<nint, void> Close;

        internal static bool Load()
        {
            if (Volatile.Read(ref state) != 0) return state > 0;
            lock (gate)
            {
                if (state == 0) Volatile.Write(ref state, TryLoad() ? 1 : -1);
                return state > 0;
            }
        }

        private static bool TryLoad()
        {
            foreach (var (library, suffixes) in Candidates())
            {
                if (!NativeLibrary.TryLoad(library, out nint handle)) continue;
                foreach (string suffix in suffixes)
                {
                    if (NativeLibrary.TryGetExport(handle, "ubrk_open" + suffix, out nint open) &&
                        NativeLibrary.TryGetExport(handle, "ubrk_first" + suffix, out nint first) &&
                        NativeLibrary.TryGetExport(handle, "ubrk_next" + suffix, out nint next) &&
                        NativeLibrary.TryGetExport(handle, "ubrk_close" + suffix, out nint close))
                    {
                        Open = (delegate* unmanaged[Cdecl]<int, byte*, char*, int, int*, nint>)open;
                        First = (delegate* unmanaged[Cdecl]<nint, int>)first;
                        Next = (delegate* unmanaged[Cdecl]<nint, int>)next;
                        Close = (delegate* unmanaged[Cdecl]<nint, void>)close;
                        return true;
                    }
                }
                NativeLibrary.Free(handle);
            }
            return false;
        }

        private static IEnumerable<(string Library, string[] Suffixes)> Candidates()
        {
            if (OperatingSystem.IsWindows())
            {
                yield return (Path.Combine(Environment.SystemDirectory, "icu.dll"), [""]);
                yield break;
            }
            if (OperatingSystem.IsMacOS())
            {
                yield return ("/usr/lib/libicucore.dylib", [""]);
                yield break;
            }
            const int Newest = 99, Oldest = 50;
            for (int version = Newest; version >= Oldest; version--)
                yield return ($"libicuuc.so.{version}", [$"_{version}", ""]);
            // 只有无版本号的 libicuuc.so 时，后缀版本未知，逐个试。
            yield return ("libicuuc.so", ["", .. Enumerable.Range(Oldest, Newest - Oldest + 1).Reverse().Select(v => $"_{v}")]);
        }
    }
}
