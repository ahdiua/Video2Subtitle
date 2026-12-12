using System.CommandLine;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

internal static class PipelineCommands
{
    private sealed class NoteOptions
    {
        internal readonly Option<string> Mode = new("--annotations")
            { Description = "智能译注档位，省略档位时为精选", Arity = ArgumentArity.ZeroOrOne };
        internal readonly Option<string?> Model = new("--annotation-model") { Description = "译注模型，默认沿用分析模型" };
        internal readonly Option<bool> Right = new("--annotations-right") { Description = "新生成的译注显示在右上角" };

        internal void Add(Command command)
        {
            Mode.AcceptOnlyFromAmong("off", "selected", "standard", "detailed");
            command.Add(Mode);
            command.Add(Model);
            command.Add(Right);
        }

        internal PipelineOptions Apply(ParseResult result, PipelineOptions options, bool standalone = false)
        {
            string? value = result.GetValue(Mode);
            var mode = string.IsNullOrEmpty(value)
                ? standalone || result.GetResult(Mode) != null ? AnnotationMode.Selected : AnnotationMode.Off
                : Enum.Parse<AnnotationMode>(value, true);
            return options with
            {
                Annotations = mode, AnnotationsRight = result.GetValue(Right),
                AnnotationRoute = result.GetValue(Model) is { } model ? LlmRoute.Parse(model) : null
            };
        }
    }

    internal static Command Annotate()
    {
        var video = new Argument<string>("video");
        var force = new Option<bool>("--force") { Description = "重新生成，保留手动译注" };
        var limit = SplitCommand.MaxCostOption();
        var root = new Option<string?>("--projects-root");
        var command = new Command("annotate", "为已有译文生成译注，默认精选，不重译或导出") { video, force, limit, root };
        var notes = new NoteOptions();
        notes.Add(command);
        command.SetAction(async (r, ct) =>
        {
            try
            {
                var options = notes.Apply(r, new(MaxCost: r.GetValue(limit)), true);
                if (options.Annotations == AnnotationMode.Off) return 0;
                var settings = await new SettingsStore().LoadAsync(ct);
                if (r.GetValue(root) is { } path) settings = settings with { ProjectsRoot = Path.GetFullPath(path) };
                var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
                var result = await new ProjectAnnotations(store, settings).RunAsync(r.GetValue(video)!, options, r.GetValue(force), ct,
                    new ConsoleStages(Console.Out));
                Console.WriteLine(result.Skipped ? "译注未变化。" : $"已保存 {result.Cues.Count(c => c.Annotation?.Visible == true)} 条译注。");
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        });
        return command;
    }

    internal static Command Create(bool run, SettingsStore? settingsStore = null,
        Func<ProjectStore, AppSettings, PipelineRunner>? createRunner = null)
    {
        var video = new Argument<string>("video") { Description = "视频文件路径" };
        var layout = new Option<string?>("--layout")
        {
            Description = run
                ? "translation-above、source-above、translation-only 或 source-only，默认沿用项目上次的布局，没有时按设置；source-only 不翻译，默认先分析再校对原文（可用 --no-proofread 跳过）"
                : "translation-above、source-above、translation-only 或 source-only，默认沿用项目上次的布局，没有时按设置"
        };
        var style = new Option<string?>("--style") { Description = $"ASS 字幕样式（{string.Join("、", AssStyle.PresetIds)}），默认沿用项目样式" };
        var format = new Option<string>("--format") { Description = "字幕文件格式", DefaultValueFactory = _ => "ass" };
        format.AcceptOnlyFromAmong("ass", "srt", "both");
        var output = new Option<string?>("--out") { Description = "字幕文件或目录，默认写在视频旁边" };
        var overwrite = new Option<bool>("--overwrite") { Description = "允许覆盖手工修改或未记录的字幕文件" };
        var root = new Option<string?>("--projects-root") { Description = "指定项目根目录，可用于导出项目副本" };
        var command = new Command(run ? "run" : "export", run ? "运行从抽音到字幕导出的完整流水线" : "从项目字幕离线导出")
            { video, layout, style, format, output, overwrite, root };
        var hide = new Option<bool>("--hide-annotations") { Description = "导出时隐藏译注" };
        var srt = new Option<bool>("--srt-annotations") { Description = "将译注作为附加文本行写入 SRT" };
        command.Add(hide);
        command.Add(srt);
        var notes = new NoteOptions();
        var preset = new Option<string?>("--preset") { Description = "场景预设" };
        preset.AcceptOnlyFromAmong("anime", "lecture");
        var src = new Option<string?>("--src") { Description = "源语言，默认沿用项目设置" };
        var tgt = new Option<string?>("--tgt") { Description = "目标语言，默认沿用项目设置" };
        var from = new Option<string?>("--from-stage") { Description = "从该阶段起强制重跑" };
        from.AcceptOnlyFromAmong(Enum.GetNames<StageName>().Select(s => s.ToLowerInvariant()).ToArray());
        var modes = new TranslationModeOptions("使用批量翻译", "使用实时翻译");
        var noWait = new Option<bool>("--no-wait") { Description = "批量翻译提交后返回，下次运行时收集" };
        var proofread = new Option<bool>("--proofread") { Description = "仅原文布局时校对原文（与 --no-proofread 互斥）" };
        var noProofread = new Option<bool>("--no-proofread") { Description = "仅原文布局时跳过全片分析和原文校对（与 --proofread 互斥）" };
        var webSearch = new Option<bool>("--web-search") { Description = "分析时联网查证人名和术语的译名（默认按设置）" };
        var noWebSearch = new Option<bool>("--no-web-search") { Description = "分析时不联网查证" };
        var models = new Option<bool>("--use-settings-models") { Hidden = true };
        var maxCost = SplitCommand.MaxCostOption();
        if (run)
        {
            notes.Add(command);
            modes.AddTo(command);
            foreach (Option option in new Option[] { preset, src, tgt, from, noWait, proofread, noProofread, webSearch, noWebSearch, maxCost, models }) command.Add(option);
            command.Validators.Add(result =>
            {
                if (result.GetValue(proofread) && result.GetValue(noProofread))
                    result.AddError("--proofread 和 --no-proofread 互斥，请只指定一个。");
                if (result.GetValue(webSearch) && result.GetValue(noWebSearch))
                    result.AddError("--web-search 和 --no-web-search 互斥，请只指定一个。");
            });
        }

        command.SetAction(async (r, ct) =>
        {
            try
            {
                var settings = await (settingsStore?.LoadAsync(ct) ?? CliSettings.LoadAsync(ct));
                if (r.GetValue(root) is string folder) settings = settings with { ProjectsRoot = Path.GetFullPath(folder) };
                var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
                string path = r.GetValue(video)!;
                var options = new ExportOptions(ParseLayout(r.GetValue(layout)), r.GetValue(style),
                    Enum.Parse<SubtitleFormat>(r.GetValue(format)!, true), r.GetValue(output), r.GetValue(overwrite))
                    { HideAnnotations = r.GetValue(hide), SrtAnnotations = r.GetValue(srt) };
                if (!run)
                {
                    var result = await new ProjectExport(store, settings).RunAsync(path, options, ct: ct);
                    Console.WriteLine(result.Skipped ? "输入未变，已跳过导出。" : "导出完成。");
                    PrintFontNotes(result.Fonts);
                    foreach (string file in result.Files) Console.WriteLine(file);
                    return 0;
                }
                if (r.GetValue(models)) r.InvocationConfiguration.Output.WriteLine(
                    "模型已默认跟随设置，此选项不再需要；要用新模型重做已完成的阶段，请用 --from-stage");
                var pipeline = new PipelineOptions(r.GetValue(preset) is string p ? Enum.Parse<Preset>(p, true) : null,
                    r.GetValue(src), r.GetValue(tgt), r.GetValue(from) is string f ? Enum.Parse<StageName>(f, true) : null,
                    r.GetValue(modes.Batch), r.GetValue(modes.Realtime), r.GetValue(noWait), r.GetValue(maxCost), options)
                    {
                        FullContext = r.GetValue(modes.FullContext),
                        Proofread = r.GetValue(proofread) ? true : r.GetValue(noProofread) ? false : null,
                        AnalyzeWebSearch = r.GetValue(webSearch) ? true : r.GetValue(noWebSearch) ? false : null
                    };
                pipeline = notes.Apply(r, pipeline);
                var runner = createRunner?.Invoke(store, settings) ?? new PipelineRunner(store, settings);
                var summary = await runner.RunAsync(path, pipeline, new ConsoleStages(Console.Out), ct);
                if (summary.Stages.GetValueOrDefault(StageName.Translate, StageStatus.Pending) != StageStatus.Pending && summary.CorrelationId is { } correlation)
                {
                    var file = new FileInfo(path);
                    await TranslationCommands.PrintUsageAsync(store.GetPaths(file.FullName, file.Length).Llm, correlation, ct);
                }
                string unknown = summary.UnknownCostRows == 0 ? "" : $"，另有 {summary.UnknownCostRows} 笔费用未知";
                Console.WriteLine($"本次已知费用 ${summary.TotalCost:F8}{unknown}，耗时 {summary.Elapsed.TotalSeconds:F2} 秒。");
                PrintFontNotes(summary.Fonts);
                foreach (string file in summary.OutputFiles) Console.WriteLine(file);
                return summary.Outcome == PipelineOutcome.Failed ? 1 : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        });
        return command;
    }

    internal static void PrintFontNotes(IReadOnlyList<AssFontUsage> fonts)
    {
        foreach (var font in fonts.Where(f => !f.PreferredInstalled))
            Console.WriteLine((font.PreferredIsVariable, font.UsedInstalled) switch
            {
                (true, true) => $"字体 {font.PreferredFont} 是可变字体，字幕里粗细会出错，已改用 {font.UsedFont}",
                (true, false) => $"字体 {font.PreferredFont} 是可变字体，字幕里粗细会出错，播放器会换用其他字体",
                (false, true) => $"字体 {font.PreferredFont} 未安装，已改用 {font.UsedFont}",
                _ => $"字体 {font.PreferredFont} 未安装，播放器会换用其他字体"
            });
    }

    private static SubtitleLayout? ParseLayout(string? value)
    {
        if (value == null) return null;
        string name = value.Replace("-", "");
        foreach (var layout in Enum.GetValues<SubtitleLayout>())
            if (layout.ToString().Equals(name, StringComparison.OrdinalIgnoreCase)) return layout;
        throw new ArgumentException("未知布局，可选 translation-above、source-above、translation-only 或 source-only。");
    }

    internal sealed class ConsoleStages(TextWriter output) : IProgress<PipelineProgress>
    {
        public void Report(PipelineProgress value)
        {
            if (value.Event == PipelineEvent.Log) output.WriteLine(value.Message);
            else if (value.Event != PipelineEvent.Progress)
                output.WriteLine($"{value.Stage} {value.Message}（{value.Completed}/{value.Total}，累计 ${value.TotalCost:F8}）");
        }
    }
}
