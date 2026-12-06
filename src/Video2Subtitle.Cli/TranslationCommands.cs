using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

internal static class TranslationCommands
{
    private static readonly (CueFlags Flag, string Label)[] Flags =
    [
        (CueFlags.TooLong, "超长"), (CueFlags.TooFast, "超速"), (CueFlags.TooShort, "过短"),
        (CueFlags.Edited, "已编辑"), (CueFlags.NeedsReview, "待复核")
    ];

    internal static Command Analyze() => Create(analyze: true);
    internal static Command Translate() => Create(analyze: false);

    private static Command Create(bool analyze)
    {
        var video = new Argument<string>("video");
        var force = new Option<bool>("--force") { Description = analyze ? "重新生成全片参考，包括人工编辑的内容" : "重译自动译文，保留已编辑译文" };
        var dump = new Option<bool>("--dump") { Description = analyze ? "打印全片参考" : "按时间打印原文、译文、修正和标记" };
        var maxCost = SplitCommand.MaxCostOption();
        var route = new Option<string?>("--route") { Description = "本次翻译路由 provider:model[:level]" };
        var command = new Command(analyze ? "analyze" : "translate", analyze ? "分析整片字幕，生成人物与术语参考" : "结合全片参考翻译字幕")
            { video, force, dump, maxCost };
        if (!analyze) command.Add(route);
        command.SetAction(async (r, ct) =>
        {
            var timer = Stopwatch.StartNew();
            var settings = await new SettingsStore().LoadAsync(ct);
            var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
            string source = r.GetValue(video)!;
            string prefix = Guid.NewGuid().ToString("N");
            var budget = r.GetValue(maxCost) is decimal limit ? new LlmCostBudget(limit) : null;
            ProjectPaths? paths = null;
            try
            {
                var file = new FileInfo(source);
                if (!file.Exists) throw new FileNotFoundException("找不到视频文件", source);
                paths = store.GetPaths(file.FullName, file.Length);
                Cue[] cues;
                if (analyze)
                {
                    var result = await new ProjectAnalysis(store, settings).RunAsync(source, r.GetValue(force),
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
                    var selected = r.GetValue(route) is { } value ? ParseRoute(value) : null;
                    var result = await new ProjectTranslation(store, settings).RunAsync(source, r.GetValue(force), routeOverride: selected,
                        budget: budget, correlationPrefix: prefix, progress: Console.WriteLine, ct: ct);
                    cues = result.Cues;
                    Console.WriteLine(result.Skipped ? "命中翻译缓存。" : "翻译完成。");
                    Console.WriteLine($"本次处理的批次中，共丢弃 {result.Batches.Sum(b => b.DiscardedSourceFixes)} 条 src_fix（含批缓存记录）。");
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
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            finally
            {
                decimal? cost = paths == null ? 0m : await LlmCostBudget.ReadCostAsync(paths.Llm, prefix, CancellationToken.None);
                Console.WriteLine($"本次费用 {cost?.ToString("$0.##########", CultureInfo.InvariantCulture) ?? "未知"}，耗时 {timer.Elapsed.TotalSeconds:F2} 秒。");
            }
        });
        return command;
    }

    internal static LlmRoute ParseRoute(string value, bool requireLevel = false)
    {
        string[] parts = value.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 3 || requireLevel && parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace) ||
            !Enum.TryParse<LlmProvider>(parts[0], true, out var provider) || !Enum.IsDefined(provider))
            throw new ArgumentException(requireLevel ? "路由格式应为 provider:model:level" : "路由格式应为 provider:model[:level]");
        return new(provider, parts[1], parts.ElementAtOrDefault(2));
    }
}
