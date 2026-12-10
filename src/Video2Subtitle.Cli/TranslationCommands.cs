using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

internal static class TranslationCommands
{
    private static readonly (CueFlags Flag, string Label)[] Flags =
    [
        (CueFlags.TooLong, "超长"), (CueFlags.TooFast, "超速"), (CueFlags.TooShort, "过短"),
        (CueFlags.Edited, "已编辑"), (CueFlags.NeedsReview, "待复核")
    ];

    internal static Command Analyze(SettingsStore? settingsStore = null, ILlmClient? client = null) =>
        Create(analyze: true, settingsStore, client);
    internal static Command Retranslate()
    {
        var video = new Argument<string>("video");
        var ids = new Option<string>("--ids") { Required = true, Description = "字幕 id 或范围，例如 12,15-18" };
        var hint = new Option<string?>("--hint") { Description = "本次重译的补充说明" };
        var root = new Option<string?>("--projects-root") { Description = "本次命令使用的项目根目录" };
        var limit = SplitCommand.MaxCostOption();
        var command = new Command("retranslate", "实时重译选中的字幕") { video, ids, hint, root, limit };
        command.SetAction(async (r, ct) =>
        {
            try
            {
                var settings = await CliSettings.LoadAsync(ct);
                if (r.GetValue(root) is string folder) settings = settings with { ProjectsRoot = Path.GetFullPath(folder) };
                var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
                string path = r.GetValue(video)!;
                var project = await store.ReadSegmentedAsync(path, ct);
                var cues = await store.ReadCuesAsync(project, ct);
                int[] selection = ParseIds(r.GetValue(ids)!, cues.Select(c => c.Id));
                var result = await new ProjectTranslation(store, settings).RetranslateAsync(path, selection, r.GetValue(hint),
                    r.GetValue(limit), new ConsoleTranslationProgress(), ct);
                Console.WriteLine($"重译 {result.Applied} 条，费用 {result.Cost:$0.0000}。");
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Console.Error.WriteLine(ex.Message); return 1; }
        });
        return command;
    }

    internal static int[] ParseIds(string text, IEnumerable<int> available)
    {
        var sorted = available.Distinct().Order().ToArray();
        SortedSet<int> result = [];
        foreach (string part in text.Split(','))
        {
            string[] ends = part.Split('-', StringSplitOptions.TrimEntries);
            if (ends.Length > 2 || !int.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first) ||
                !int.TryParse(ends[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int last) || first > last)
                throw new ArgumentException($"无效的字幕 id 或范围“{part}”。");
            int lo = Array.BinarySearch(sorted, first), hi = Array.BinarySearch(sorted, last);
            if (lo < 0 || hi < 0 || hi - lo != (long)last - first) throw new ArgumentException($"字幕 id 不存在：“{part}”。");
            for (int i = lo; i <= hi; i++) result.Add(sorted[i]);
        }
        return result.ToArray();
    }

    private sealed class ConsoleTranslationProgress : IProgress<Video2Subtitle.Core.Pipeline.PipelineProgress>
    {
        public void Report(Video2Subtitle.Core.Pipeline.PipelineProgress value) => Console.WriteLine(value.Message);
    }
    internal static Command Translate(SettingsStore? settingsStore = null, ILlmClient? client = null) =>
        Create(analyze: false, settingsStore, client);

    internal static Command Proofread(SettingsStore? settingsStore = null, ILlmClient? client = null)
    {
        var video = new Argument<string>("video") { Description = "视频文件路径" };
        var force = new Option<bool>("--force") { Description = "忽略已有校对或翻译记录，重新校对原文" };
        var maxCost = SplitCommand.MaxCostOption();
        var route = new Option<string?>("--route") { Description = "本次校对路由 " + LlmRoute.Syntax };
        var root = new Option<string?>("--projects-root") { Description = "本次命令使用的项目根目录" };
        var command = new Command("proofread", "结合全片参考校对语音识别原文") { video, force, maxCost, route, root };
        command.SetAction(async (r, ct) =>
        {
            var timer = Stopwatch.StartNew();
            var output = r.InvocationConfiguration.Output;
            var error = r.InvocationConfiguration.Error;
            var settings = await (settingsStore?.LoadAsync(ct) ?? CliSettings.LoadAsync(ct));
            if (r.GetValue(root) is string folder) settings = settings with { ProjectsRoot = Path.GetFullPath(folder) };
            var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
            string source = r.GetValue(video)!;
            string prefix = Guid.NewGuid().ToString("N");
            var budget = LlmCostBudget.FromLimits(r.GetValue(maxCost), settings.MaxCostPerRun);
            ProjectPaths? paths = null;
            bool attempted = false;
            try
            {
                var selected = r.GetValue(route) is { } value ? settings.OpenAiCompatible.Bind(LlmRoute.Parse(value)) : null;
                var file = new FileInfo(source);
                if (!file.Exists) throw new FileNotFoundException("找不到视频文件", source);
                paths = store.GetPaths(file.FullName, file.Length);
                bool forced = r.GetValue(force);
                var project = await store.ReadSegmentedAsync(source, ct);
                // 上次校对中断（有输入哈希但没完成）时，同一条命令接着跑，复用已完成批次，不换缓存代。
                bool unfinished = project.Stages.GetValueOrDefault(StageName.Proofread) is { InputHash: not null, Status: not StageStatus.Done };
                if (unfinished)
                {
                    forced = false;
                    output.WriteLine("上次校对没有完成，接着上次的进度继续。");
                }
                else if (!forced && project.Stages.GetValueOrDefault(StageName.Translate)?.Status == StageStatus.Done)
                {
                    output.WriteLine("这个项目已经翻译过，翻译时已给出原文修正。要重新校对请加 --force。");
                    return 1;
                }
                attempted = true;
                var logProgress = new PipelineCommands.ConsoleStages(output);
                var result = await new ProjectProofreading(store, settings, client).RunAsync(source, forced, selected,
                    budget, prefix, output.WriteLine, ct, logProgress);
                output.WriteLine(result.Skipped ? "命中校对缓存。" : "原文校对完成。");
                output.WriteLine($"共 {result.Batches} 批，{result.Fixes} 处修正，丢弃 {result.Discarded} 处。");
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error.WriteLine(SettingsChecks.Redact(ex.Message, settings,
                    summarize: PipelineErrors.Classify(ex) != PipelineFailure.AntigravityModelSelection));
                return 1;
            }
            finally
            {
                if (attempted && paths != null)
                {
                    await PrintUsageAsync(paths.Llm, LlmPurpose.Proofread, prefix, CancellationToken.None, output);
                    var (known, unknown) = await LlmCostBudget.ReadCostsAsync(paths.Llm, prefix, CancellationToken.None);
                    string pending = unknown == 0 ? "" : $"，另有 {unknown} 行费用未知";
                    output.WriteLine($"本次费用 {known.ToString("$0.##########", CultureInfo.InvariantCulture)}{pending}，耗时 {timer.Elapsed.TotalSeconds:F2} 秒。");
                }
            }
        });
        return command;
    }

    private static Command Create(bool analyze, SettingsStore? settingsStore = null, ILlmClient? client = null)
    {
        var video = new Argument<string>("video");
        var force = new Option<bool>("--force") { Description = analyze ? "重新生成全片参考，包括人工编辑的内容" : "重译自动译文，保留已编辑译文" };
        var dump = new Option<bool>("--dump") { Description = analyze ? "打印全片参考" : "按时间打印原文、译文、修正和标记" };
        var maxCost = SplitCommand.MaxCostOption();
        var route = new Option<string?>("--route") { Description = "本次翻译路由 " + LlmRoute.Syntax };
        var modes = new TranslationModeOptions("通过 Vertex batch prediction 翻译，按 batch 价格估算", "强制实时翻译，与 --batch、--full-context 互斥");
        var resume = new Option<bool>("--resume-missing") { Description = "批量模式下继承失败任务结果与费用，只续译缺项，与 --force 互斥" };
        var noWait = new Option<bool>("--no-wait") { Description = "提交 batch 后退出，下次运行 --batch 接回任务" };
        var webSearch = new Option<bool>("--web-search") { Description = "分析时联网查证人名和术语的译名（默认按设置）" };
        var noWebSearch = new Option<bool>("--no-web-search") { Description = "分析时不联网查证" };
        var command = new Command(analyze ? "analyze" : "translate", analyze ? "分析整片字幕，生成人物与术语参考" : "结合全片参考翻译字幕")
            { video, force, dump, maxCost };
        if (analyze)
        {
            command.Add(webSearch);
            command.Add(noWebSearch);
            command.Validators.Add(result =>
            {
                if (result.GetValue(webSearch) && result.GetValue(noWebSearch))
                    result.AddError("--web-search 和 --no-web-search 互斥，请只指定一个。");
            });
        }
        else { command.Add(route); modes.AddTo(command); command.Add(resume); command.Add(noWait); }
        command.SetAction(async (r, ct) =>
        {
            var timer = Stopwatch.StartNew();
            var settings = await (settingsStore?.LoadAsync(ct) ?? CliSettings.LoadAsync(ct));
            var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
            string source = r.GetValue(video)!;
            string prefix = Guid.NewGuid().ToString("N");
            var budget = LlmCostBudget.FromLimits(r.GetValue(maxCost), settings.MaxCostPerRun);
            ProjectPaths? paths = null;
            bool useBatch = false;
            try
            {
                var selected = !analyze && r.GetValue(route) is { } value ? settings.OpenAiCompatible.Bind(LlmRoute.Parse(value)) : null;
                var mode = analyze ? TranslationMode.Realtime : settings.SelectTranslationMode(r.GetValue(modes.Batch), r.GetValue(modes.Realtime), r.GetValue(modes.FullContext));
                useBatch = mode == TranslationMode.Batch;
                if (!analyze && r.GetValue(resume) && (!useBatch || r.GetValue(force)))
                    throw new ArgumentException("--resume-missing 仅用于批量续译，与全量重译 --force 互斥。");
                if (useBatch) Console.WriteLine("批量翻译的各批并行，只参考前文原文，批次交界处的人名和称呼可能不一致。");
                var file = new FileInfo(source);
                if (!file.Exists) throw new FileNotFoundException("找不到视频文件", source);
                paths = store.GetPaths(file.FullName, file.Length);
                var logProgress = new PipelineCommands.ConsoleStages(Console.Out);
                Cue[] cues;
                if (analyze)
                {
                    bool? search = r.GetValue(webSearch) ? true : r.GetValue(noWebSearch) ? false : null;
                    var result = await new ProjectAnalysis(store, settings, client) { LogProgress = logProgress, WebSearch = search }.RunAsync(source, r.GetValue(force),
                        budget: budget, correlationPrefix: prefix, ct: ct);
                    cues = result.Cues;
                    Console.WriteLine(result.ManuallyEdited ? "已保留人工编辑的全片参考。" : result.Skipped ? "命中分析缓存。" : "全片分析完成。");
                    var bible = result.Bible;
                    if (result.SuspiciousFields.Length > 0)
                        Console.WriteLine($"全片参考疑有异常字符，请复核：{string.Join("、", result.SuspiciousFields)}。");
                    Console.WriteLine($"人物 {bible.Characters.Length}，术语 {bible.Terms.Length}。");
                    if (r.GetValue(dump))
                    {
                        Console.WriteLine($"概要　{bible.Synopsis}\n基调　{bible.Tone}");
                        foreach (var c in bible.Characters) Console.WriteLine($"人物　{c.Source} → {c.Target}　{c.Gender}　{c.Notes}");
                        foreach (var t in bible.Terms) Console.WriteLine($"术语　{t.Source} → {t.Target}　{t.Note}");
                    }
                }
                else
                {
                    var service = new ProjectTranslation(store, settings, client);
                    if (useBatch)
                    {
                        var result = r.GetValue(resume)
                            ? await service.ResumeMissingBatchAsync(source, r.GetValue(noWait), selected, budget, prefix, Console.WriteLine, ct, logProgress)
                            : await service.RunBatchAsync(source, r.GetValue(noWait), r.GetValue(force), selected,
                            budget, prefix, Console.WriteLine, ct, logProgress);
                        if (result.Cues == null)
                        {
                            Console.WriteLine($"云端任务 {result.Job?.Name}（{result.Job?.State}），可再次运行 translate --batch 收集。");
                            return 0;
                        }
                        cues = result.Cues;
                        Console.WriteLine(result.Skipped ? "命中 batch 翻译缓存。" : "batch 翻译完成。");
                        Console.WriteLine($"丢弃 {result.DiscardedSourceFixes} 条 src_fix。");
                    }
                    else
                    {
                        if (r.GetValue(noWait)) throw new ArgumentException("--no-wait 仅用于批量翻译。");
                        var result = await service.RunOnlineAsync(source, mode == TranslationMode.FullContext, r.GetValue(force), routeOverride: selected,
                            budget: budget, correlationPrefix: prefix, progress: Console.WriteLine, ct: ct, logProgress: logProgress);
                        cues = result.Cues;
                        Console.WriteLine(result.Skipped ? "命中翻译缓存。" : "翻译完成。");
                        Console.WriteLine($"本次处理的批次中，共丢弃 {result.Batches.Sum(b => b.DiscardedSourceFixes)} 条 src_fix（含批缓存记录）。");
                    }
                    if (r.GetValue(dump))
                        foreach (var cue in cues.OrderBy(c => c.StartMs))
                        {
                            string fix = cue.SourceFix is { } correction ? $"　原文修正 {correction}" : "";
                            string flags = string.Join("、", Flags.Where(f => cue.Flags.HasFlag(f.Flag)).Select(f => f.Label));
                            Console.WriteLine($"{TimeSpan.FromMilliseconds(cue.StartMs):hh\\:mm\\:ss\\.fff} {cue.Source} → {cue.Translation} [{(flags.Length == 0 ? "无" : flags)}]{fix}");
                        }
                }
                string counts = string.Join("，", Flags.Select(f => $"{f.Label} {cues.Count(c => c.Flags.HasFlag(f.Flag))}"));
                Console.WriteLine($"共 {cues.Length} 条，{counts}。");
                return 0;
            }
            catch (TranslationIncompleteException ex)
            {
                Console.Error.WriteLine($"{ex.Message} 已完成 {ex.CompletedBatches.Length} 批，丢弃的 src_fix（含缓存） {ex.CompletedBatches.Sum(b => b.DiscardedSourceFixes)} 条。");
                return 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(SettingsChecks.Redact(ex.Message, settings,
                    summarize: PipelineErrors.Classify(ex) != PipelineFailure.AntigravityModelSelection));
                return 1;
            }
            finally
            {
                if (!analyze && paths != null) await PrintUsageAsync(paths.Llm, prefix, CancellationToken.None);
                var (known, unknown) = paths == null ? (0m, 0) : await LlmCostBudget.ReadCostsAsync(paths.Llm, prefix, CancellationToken.None);
                string label = useBatch ? "本次已入账费用" : "本次费用";
                string pending = unknown == 0 ? "" : $"，另有 {unknown} 行费用未知";
                Console.WriteLine($"{label} {known.ToString("$0.##########", CultureInfo.InvariantCulture)}{pending}，耗时 {timer.Elapsed.TotalSeconds:F2} 秒。");
            }
        });
        return command;
    }

    internal static Task PrintUsageAsync(string log, string correlation, CancellationToken ct) =>
        PrintUsageAsync(log, LlmPurpose.Translate, correlation, ct);

    internal static async Task PrintUsageAsync(string log, LlmPurpose purpose, string correlation, CancellationToken ct, TextWriter? output = null)
    {
        var usage = await LlmCostBudget.ReadUsageAsync(log, purpose, correlation, ct);
        decimal ratio = usage.Input == 0 ? 0 : (decimal)usage.Cached / usage.Input;
        string unknown = usage.UnknownCostRows == 0 ? "" : $"，另有 {usage.UnknownCostRows} 笔费用未知";
        string missing = usage.MissingUsage == 0 ? "" : $"，{usage.MissingUsage} 笔未报告 token 用量";
        string label = purpose == LlmPurpose.Proofread ? "校对" : "翻译";
        (output ?? Console.Out).WriteLine($"本次已入账{label}请求 {usage.Requests} 次，输入 {usage.Input} token，缓存命中 {usage.Cached}（{ratio:P1}），" +
            $"输出 {usage.Output + usage.Thoughts} token（含思考 {usage.Thoughts}），已知费用 ${usage.KnownCost:0.##########}{unknown}{missing}。");
    }

    internal static Command Batch()
    {
        var root = new Command("batch", "管理本项目的 Vertex 批量翻译任务");
        var source = new Argument<string>("video");
        var display = new Option<string>("--job") { Required = true, Description = "未确认轮次的唯一显示名" };
        var absent = new Option<bool>("--confirmed-absent") { Description = "已在 Vertex 控制台确认没有该同名任务" };
        var abandon = new Command("abandon", "确认云端不存在同名任务后，放弃本地未确认的提交") { source, display, absent };
        abandon.SetAction(async (r, ct) =>
        {
            try
            {
                var settings = await CliSettings.LoadAsync(ct);
                var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
                await new ProjectTranslation(store, settings).AbandonBatchAsync(r.GetValue(source)!, r.GetValue(display)!,
                    r.GetValue(absent), Console.WriteLine, ct);
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Console.Error.WriteLine(ex.Message); return 1; }
        });
        root.Add(abandon);
        foreach (bool cancel in new[] { false, true })
        {
            var video = new Argument<string>("video");
            var job = new Option<string?>("--job") { Description = "只操作指定任务名，默认处理本项目待收集的任务" };
            var command = new Command(cancel ? "cancel" : "status", cancel ? "取消进行中的任务" : "查询云端状态") { video, job };
            command.SetAction(async (r, ct) =>
            {
                try
                {
                    var settings = await CliSettings.LoadAsync(ct);
                    var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
                    var found = await new ProjectTranslation(store, settings).ManageBatchAsync(r.GetValue(video)!, cancel,
                        r.GetValue(job), Console.WriteLine, ct, new PipelineCommands.ConsoleStages(Console.Out));
                    if (found.Length == 0) Console.WriteLine("没有匹配的已提交任务。");
                    return 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.Error.WriteLine(ex.Message);
                    return 1;
                }
            });
            root.Add(command);
        }
        return root;
    }
}
