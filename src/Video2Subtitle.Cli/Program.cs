using System.CommandLine;
using System.Diagnostics;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Diagnostics;

Video2Subtitle.Core.Localization.UiCulture.Set("zh-CN");

var mpv = new Option<string?>("--mpv") { Description = "指定 mpv 可执行文件路径" };
var doctor = new Command("doctor", "检查外部工具的路径、版本和 OR_API 状态") { mpv };
doctor.SetAction(async (result, cancellationToken) =>
{
    var report = await EnvironmentProbe.CheckAsync(result.GetValue(mpv), cancellationToken);
    foreach (var tool in report.Tools)
    {
        Console.WriteLine($"{tool.Name}：{tool.Path ?? "未找到"}（{tool.Version ?? tool.Error}）");
    }
    Console.WriteLine($"OR_API：{(report.IsApiKeySet ? "已设置" : "未设置")}");
    Console.WriteLine($"OpenAI 兼容：{report.OpenAiStatus}");
});

var video = new Argument<string>("video") { Description = "视频文件路径" };
var probe = new Command("probe", "查看视频、音轨和字幕轨信息") { video };
probe.SetAction(async (result, ct) =>
{
    var settings = await new SettingsStore().LoadAsync(ct);
    var media = await new MediaProbe(new(settings), new ProcessRunner()).ProbeAsync(result.GetValue(video)!, ct);
    Console.WriteLine($"时长 {media.DurationMs} 毫秒；分辨率 {media.Width}×{media.Height}；帧率 {media.FrameRateNum}/{media.FrameRateDen}");
    Console.WriteLine($"音频偏移 {media.AudioOffsetMs} 毫秒");
    Console.WriteLine($"音轨（{media.AudioTracks.Length}）");
    foreach (var track in media.AudioTracks)
        Console.WriteLine($"  0:a:{track.AudioIndex}（流 {track.StreamIndex}） {track.Codec}，{track.Channels} 声道，{track.SampleRate} Hz，{track.Language ?? "未知语言"} {track.Title}");
    Console.WriteLine($"字幕轨（{media.SubtitleTracks.Length}）");
    foreach (var track in media.SubtitleTracks)
        Console.WriteLine($"  0:s:{track.SubtitleIndex}（流 {track.StreamIndex}） {track.Codec}，{track.Language ?? "未知语言"} {track.Title}");
});

var extractVideo = new Argument<string>("video") { Description = "视频文件路径" };
var trackOption = new Option<int?>("--track") { Description = "从 0 开始的音轨序号，默认使用项目选定的音轨" };
var force = new Option<bool>("--force") { Description = "重新提取已完成的音轨" };
var extract = new Command("extract", "提取 16 kHz 单声道 FLAC") { extractVideo, trackOption, force };
extract.SetAction(async (result, ct) =>
{
    var timer = Stopwatch.StartNew();
    var settings = await new SettingsStore().LoadAsync(ct);
    var locator = new ToolLocator(settings);
    var runner = new ProcessRunner();
    var store = new ProjectStore(settings, new MediaProbe(locator, runner));
    var operation = new ProjectExtraction(store, new AudioExtractor(locator, runner));
    var extracted = await operation.ExtractAsync(result.GetValue(extractVideo)!, result.GetValue(trackOption),
        result.GetValue(force), new ConsoleProgress(), ct);
    Console.WriteLine(extracted.Skipped ? "输入未变化，已跳过抽音。" : "\n抽音完成。");
    Console.WriteLine($"项目目录 {extracted.Paths.DirectoryPath}");
    Console.WriteLine($"音频大小 {extracted.AudioSize} 字节，耗时 {timer.Elapsed.TotalSeconds:F2} 秒");
});

var root = new RootCommand("Video2Subtitle 字幕工具") { doctor, probe, extract, TranscribeCommand.Create(), LlmCommand.Create(),
    SplitCommand.Create(), EvalSplitCommand.Create(), TranslationCommands.Analyze(), TranslationCommands.Translate(), TranslationCommands.Proofread(), TranslationCommands.Batch(),
    TranslationCommands.Retranslate(), PipelineCommands.Create(run: true), PipelineCommands.Create(run: false), PipelineCommands.Annotate() };
return await root.Parse(args).InvokeAsync();

sealed class ConsoleProgress : IProgress<double>
{
    private int last = -1;

    public void Report(double value)
    {
        int percent = (int)(100 * value);
        if (percent != last)
            Console.Write($"\r抽音 {percent,3}%");
        last = percent;
    }
}
