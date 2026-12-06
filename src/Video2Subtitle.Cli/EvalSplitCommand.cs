using System.CommandLine;
using System.Text;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;

internal static class EvalSplitCommand
{
    private const string DefaultRoutes = "vertex:gemini-3.5-flash-lite:MINIMAL,vertex:gemini-3.5-flash:LOW";
    internal static Command Create()
    {
        var video = new Argument<string>("video");
        var reference = new Option<string>("--ref") { Required = true };
        var routes = new Option<string>("--routes") { DefaultValueFactory = _ => DefaultRoutes };
        var formats = new Option<string>("--formats") { DefaultValueFactory = _ => "ids,pipe" };
        var rounds = new Option<int>("--rounds") { DefaultValueFactory = _ => 3 };
        var maxCost = SplitCommand.MaxCostOption();
        var split = new Command("split", "比较断句模型与 DP 基线") { video, reference, routes, formats, rounds, maxCost };
        split.SetAction(async (r, ct) =>
        {
            var settings = await new SettingsStore().LoadAsync(ct);
            var service = SplitCommand.Service(settings);
            string path = r.GetValue(video)!;
            var file = new FileInfo(path);
            string log = Path.Combine(settings.ProjectsRoot, ProjectStore.DirectoryName(file.FullName, file.Length), ProjectPaths.LlmFile);
            var ass = SplitReference.Parse(await File.ReadAllLinesAsync(r.GetValue(reference)!, ct));
            if (ass.Dialogue.Length == 0) throw new InvalidDataException("参考 ASS 中没有 Default 对白。");
            int repeats = r.GetValue(rounds);
            if (repeats <= 0) throw new ArgumentException("--rounds 必须为正数");
            var combos = (from route in r.GetValue(routes)!.Split(',', StringSplitOptions.TrimEntries).Distinct()
                          where !route.Equals("dp", StringComparison.OrdinalIgnoreCase)
                          from format in r.GetValue(formats)!.Split(',', StringSplitOptions.TrimEntries).Distinct()
                          select (Route: ParseRoute(route), Format: format.ToLowerInvariant() switch
                          {
                              "pipe" => SplitFormat.Pipe,
                              "ids" => SplitFormat.Ids,
                              _ => throw new ArgumentException("未知断句格式")
                          })).ToArray();
            var results = combos.ToDictionary(k => k, _ => new List<Observation>());
            var baseline = Observe(await service.RunAsync(path, null, true, SplitFormat.Ids, true, ct, evaluation: true), ass, 0);
            string output = Path.Combine(".codex-runs", $"eval-split-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.md");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            List<string> errors = [];
            var budget = r.GetValue(maxCost) is decimal limit ? new LlmCostBudget(limit) : null;
            decimal? spent = 0;
            string? stopped = null;
            await Save();
            var jobs = Enumerable.Range(1, repeats).SelectMany(round => combos.Select(combo => (round, combo))).ToArray();
            Random.Shared.Shuffle(jobs);
            foreach (var (round, combo) in jobs)
            {
                if (budget != null && (spent == null || spent >= budget.Limit))
                {
                    stopped = "费用未知或已达预算，停止后续组合。";
                    break;
                }
                string prefix = Guid.NewGuid().ToString("N");
                SplitResult? result = null;
                try
                {
                    result = await service.RunAsync(path, null, false, combo.Format, true, ct, evaluation: true,
                        routeOverride: combo.Route, budget: budget, correlationPrefix: prefix);
                }
                catch (LlmBudgetException ex)
                {
                    stopped = $"{combo.Route.Model}/{combo.Format} 第 {round} 轮未完成：{ex.Message}，停止后续组合。";
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    string reason = e is HttpRequestException h ? $"HTTP {(int?)h.StatusCode}" : e.GetType().Name;
                    errors.Add($"{combo.Route.Model}/{combo.Format} 第 {round} 轮未完成（{reason}）");
                    Console.Error.WriteLine(errors[^1]);
                }
                decimal? cost = await LlmCostBudget.ReadCostAsync(log, prefix, ct);
                spent += cost;
                if (result != null)
                {
                    results[combo].Add(Observe(result, ass, cost));
                    Console.WriteLine($"已完成 {combo.Route.Model}/{combo.Format} 第 {round} 轮。");
                }
                if (stopped != null) break;
                await Save();
            }
            await Save();
            Console.WriteLine(await File.ReadAllTextAsync(output, ct));
            Console.WriteLine(Path.GetFullPath(output));
            return errors.Count == 0 ? 0 : 1;

            async Task Save()
            {
                string title = string.Concat(Path.GetFileName(path).EnumerateRunes().Take(40));
                var table = new StringBuilder("# ").AppendLine(title).AppendLine()
                    .AppendLine("| 路由及格式 | 完成轮数 | 首过 | LCS | 校验转 DP | pipe 原样组 / 逐字一致 | DP 前 >16 / >24 / >7s | 最终 >16 / >24 / >7s | 边界 F1 | 批 P50 / P95 秒 | 平均整集 USD |")
                    .AppendLine("|---|---:|---:|---:|---:|---:|---|---|---:|---:|---:|");
                var all = new List<(string Name, Summary S)>();
                Row("纯 DP", [baseline], 1, false);
                foreach (var (key, observations) in results)
                    Row($"{key.Route.Provider}/{key.Route.Model}/{key.Route.ThinkingLevel} {key.Format}", observations, repeats, key.Format == SplitFormat.Pipe);
                void Row(string name, List<Observation> observations, int target, bool pipe)
                {
                    if (observations.Count == 0)
                    {
                        table.AppendLine($"| {name} | 0/{target} 未完成 | — | — | — | — | — | — | — | — | — |");
                        return;
                    }
                    var s = Summarize(observations);
                    var groups = observations.SelectMany(o => o.Result.Batches).SelectMany(b => b.Groups).ToArray();
                    string Rate(Func<GroupDecision, bool> f) => groups.Length == 0 ? "—" : ((double)groups.Count(f) / groups.Length).ToString("P2");
                    string latency = groups.Length == 0 ? "—" : $"{s.P50:F2} / {s.P95:F2}";
                    string fidelity = pipe ? $"{Rate(g => g.Exact)} / {(double)groups.Sum(g => g.RawMatched) / Math.Max(1, groups.Sum(g => g.RawLength)):P2}" : "—";
                    table.AppendLine($"| {name} | {observations.Count}/{target} | {Rate(g => g.FirstPass)} | {(pipe ? Rate(g => g.Lcs) : "—")} | {Rate(g => g.Dp)} | {fidelity} | {Limits(observations.SelectMany(o => o.Result.BeforeDp))} | {Limits(observations.SelectMany(o => o.Result.Cues))} | {s.F1:P2} | {latency} | {s.Cost?.ToString("F6") ?? "未知"} |");
                    if (observations.Count == target && groups.Length > 0) all.Add((name, s));
                }
                var best = all.OrderByDescending(x => x.S.F1).ThenBy(x => x.S.P95).FirstOrDefault();
                var winner = all.Where(x => x.S.Eligible && x.S.Cost.HasValue && x.S.F1 >= best.S!.F1 - .02 && x.S.P95 <= best.S.P95)
                    .OrderBy(x => x.S.Cost).FirstOrDefault();
                table.AppendLine().AppendLine(combos.Length == 0 ? "本次仅测量纯 DP 基线。" :
                    all.Count != combos.Length ? "组合尚未全部完成，暂不能定型。" :
                    winner.Name == null ? "没有组合满足全部选择门槛。" : $"达到门槛且成本最低：{winner.Name}。接近门槛时需加一集复核。");
                foreach (string error in errors) table.AppendLine().AppendLine(error);
                table.AppendLine().AppendLine($"本次调用日志累计费用 USD {spent?.ToString("0.##########") ?? "未知"}，费用软上限 {budget?.Limit.ToString() ?? "不限"}。{SplitCommand.BudgetNote}。");
                if (stopped != null) table.AppendLine().AppendLine(stopped);
                string temp = output + ".tmp";
                await File.WriteAllTextAsync(temp, table.ToString(), ct);
                File.Move(temp, output, true);
            }
        });
        return new Command("eval", "评测字幕流水线") { split };
    }

    private static LlmRoute ParseRoute(string value)
    {
        string[] parts = value.Split(':');
        if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[1]) ||
            !Enum.TryParse<LlmProvider>(parts[0], true, out var provider) || !Enum.IsDefined(provider))
            throw new ArgumentException("路由格式应为 provider:model:thinking");
        return new(provider, parts[1], parts[2]);
    }

    private sealed record Observation(SplitResult Result, int Hits, int Predicted, int Reference, decimal? Cost);
    private sealed record Summary(double F1, double P50, double P95, decimal? Cost, bool Eligible);
    private static Observation Observe(SplitResult result, SplitReference ass, decimal? cost)
    {
        var (hits, predicted, reference) = ass.Boundaries(result);
        return new(result, hits, predicted, reference, cost);
    }

    private static Summary Summarize(List<Observation> rows)
    {
        var batches = rows.SelectMany(r => r.Result.Batches).ToArray();
        var groups = batches.SelectMany(b => b.Groups).ToArray();
        var latency = batches.Select(b => b.LatencyMs / 1000d).Order().ToArray();
        double Percentile(double p) => latency.Length == 0 ? 0 : latency[(int)Math.Ceiling(p * latency.Length) - 1];
        var total = rows.Sum(r => r.Predicted + r.Reference);
        bool eligible = groups.Length > 0 && groups.Count(g => g.FirstPass) >= .99 * groups.Length && groups.Count(g => g.Dp) <= .01 * groups.Length &&
            rows.All(r => SplitCommand.Long(r.Result.Cues, 24) == 0 && r.Result.Cues.All(c => c.EndMs - c.StartMs <= 7000));
        return new(total == 0 ? 1 : 2d * rows.Sum(r => r.Hits) / total, Percentile(.5), Percentile(.95),
            rows.All(r => r.Cost.HasValue) ? rows.Average(r => r.Cost) : null, eligible);
    }

    private static string Limits(IEnumerable<Cue> input)
    {
        var cues = input.ToArray();
        double n = Math.Max(1, cues.Length);
        return $"{SplitCommand.Long(cues, 16) / n:P2} / {SplitCommand.Long(cues, 24) / n:P2} / {cues.Count(c => c.EndMs - c.StartMs > 7000) / n:P2}";
    }
}
