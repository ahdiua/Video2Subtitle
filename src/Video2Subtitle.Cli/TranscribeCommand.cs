using System.CommandLine;
using System.Text;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

internal sealed class TranscribeCommand : IProgress<TranscriptionProgress>
{
    internal static Command Create()
    {
        var video = new Argument<string>("video") { Description = "视频文件路径" };
        var minutes = new Option<int>("--chunk-min") { DefaultValueFactory = _ => 5, Description = "目标块长（2–10 分钟）" };
        var concurrency = new Option<int>("--concurrency") { DefaultValueFactory = _ => 3, Description = "最大并发请求数" };
        var lang = new Option<string?>("--language") { Description = "源语言，默认使用项目设置" };
        lang.AcceptOnlyFromAmong("auto", "ja", "en", "zh");
        var style = new Option<string?>("--style") { Description = "覆盖预设的转写风格" };
        style.AcceptOnlyFromAmong("verbatim", "clean");
        var preset = new Option<string?>("--preset") { Description = "选择场景预设" };
        preset.AcceptOnlyFromAmong("anime", "lecture");
        var terms = new Option<string[]>("--keyterm") { Description = "术语，可重复指定",
            Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = false };
        var force = new Option<bool>("--force") { Description = "重新计算 VAD 并重新请求 STT（会产生费用）" };
        var dump = new Option<bool>("--dump") { Description = "按 segment 打印带时间的转写文本" };
        var command = new Command("transcribe", "从视频生成带词级时间戳的 tokens.json")
            { video, minutes, concurrency, lang, style, preset, terms, force, dump };
        command.SetAction(async (args, ct) =>
        {
            if (args.GetValue(minutes) is < 2 or > 10 || args.GetValue(concurrency) < 1)
                throw new ArgumentException("块长需在 2–10 分钟之间，并发数至少为 1");
            var settings = await CliSettings.LoadAsync(ct);
            var tools = new ToolLocator(settings);
            var runner = new ProcessRunner();
            var store = new ProjectStore(settings, new MediaProbe(tools, runner));
            var operation = new ProjectTranscription(store, new AudioExtractor(tools, runner), new SileroVad(tools, runner),
                new OpenRouterTranscriber(settings), settings);
            Preset? selected = args.GetValue(preset) switch { "anime" => Preset.Anime, "lecture" => Preset.Lecture, _ => null };
            var options = new TranscriptionOptions(args.GetValue(minutes) * 60_000L, args.GetValue(concurrency), selected,
                args.GetValue(lang), args.GetValue(style), args.GetValue(terms), args.GetValue(force));
            var result = await operation.TranscribeAsync(args.GetValue(video)!, options, new TranscribeCommand(), ct);
            if (result.Skipped) Console.WriteLine("已复用项目中的转写结果。");
            Console.WriteLine($"项目目录 {result.Paths.DirectoryPath}");
            Console.WriteLine($"块数 {result.ChunkCount}，命中缓存 {result.CachedCount}，本次已知费用 ${result.Cost:F8}，" +
                $"token 数 {result.Tokens.Length}，去重 {result.DuplicateCount}" +
                (result.UnknownCostRequests > 0 ? $"，另有 {result.UnknownCostRequests} 次请求费用未知" : ""));
            Console.WriteLine($"VAD {result.VadElapsed.TotalSeconds:F2} 秒，STT {result.SttElapsed.TotalSeconds:F2} 秒，" +
                $"总耗时 {result.Elapsed.TotalSeconds:F2} 秒");
            if (args.GetValue(dump)) Dump(result.Tokens);
        });
        return command;
    }

    public void Report(TranscriptionProgress value)
    {
        if (value.Chunk is { } chunk)
            Console.WriteLine($"块 {chunk.Index}（{value.Completed}/{value.Total}） 核心区 [{chunk.CoreStartMs},{chunk.CoreEndMs}) " +
                $"cutQuality={chunk.CutQuality}，{(value.Cached ? "缓存命中" : "完成")}，耗时 {value.Elapsed.TotalSeconds:F2} 秒，" +
                (value.Cost is decimal cost ? $"本块 ${cost:F8}" : "本块费用未知") + $"，累计 ${value.TotalCost:F8}");
        else if (value.Stage == StageName.Transcribe && (value.TotalCost > 0 || value.UnknownCostRequests > 0))
            Console.WriteLine($"转写已完成 {value.Completed}/{value.Total} 块，累计 ${value.TotalCost:F8}" +
                (value.UnknownCostRequests > 0 ? $"，另有 {value.UnknownCostRequests} 次请求费用未知" : ""));
        else if (value.Stage == StageName.Vad && value.Completed == 1)
            Console.WriteLine($"VAD {(value.Cached ? "缓存命中" : "完成")}，耗时 {value.Elapsed.TotalSeconds:F2} 秒");
        else
            Console.WriteLine(value.Stage switch { StageName.Extract => "检查项目音轨", StageName.Vad => "正在分析语音活动",
                _ => $"正在转写（0/{value.Total}）" });
    }

    private static void Dump(Token[] tokens)
    {
        static string Time(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\.fff");
        var text = new StringBuilder();
        long start = 0;
        bool previousCjk = false;
        foreach (var token in tokens)
        {
            if (text.Length == 0) start = token.StartMs;
            else if (!previousCjk && !token.IsCjk) text.Append(' ');
            text.Append(token.Text).Append(token.PunctAfter);
            previousCjk = token.IsCjk;
            if (!token.SegmentBreakAfter) continue;
            Console.WriteLine($"[{Time(start)} – {Time(token.EndMs ?? token.StartMs)}] {text}");
            text.Clear();
        }
    }
}
