using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Segmentation;

public enum SplitFormat { Ids, Pipe }
internal sealed record SplitAnswer(int? Id, int[]? Cuts, string? Text);
internal sealed record SplitAnswers(SplitAnswer[]? Groups);
public sealed record GroupDecision(int Id, int[] Cuts, bool FirstPass, bool Lcs, bool Dp, bool Exact,
    int RawMatched = 0, int RawLength = 0);
public sealed record BatchDecision(GroupDecision[] Groups, long LatencyMs, decimal? Cost, string CorrelationId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid CacheGeneration { get; init; }
    public string? BlockedReason { get; init; }
    public int?[] IgnoredGroupIds { get; init; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SplitAnswers))]
[JsonSerializable(typeof(BatchDecision))]
[JsonSerializable(typeof(SplitInputs))]
[JsonSerializable(typeof(SplitInputsV4))]
internal partial class SplitJson : JsonSerializerContext;

internal sealed class LlmSplitter(ILlmClient client, LlmRoute route, SplitFormat format, SegmentationOptions options,
    string? systemPrompt = null, LlmCostBudget? budget = null)
{
    private readonly string system = systemPrompt ?? LoadPrompt(format);

    internal static string LoadPrompt(SplitFormat format)
    {
        string name = format.ToString().ToLowerInvariant();
        using var stream = typeof(LlmSplitter).Assembly.GetManifestResourceStream($"Video2Subtitle.Core.Segmentation.Prompts.{name}.txt")
            ?? throw new InvalidDataException(UiCulture.Format(Messages.SegmentationPromptNotFound, name));
        using var reader = new StreamReader(stream);
        // 同 TranslationText.Prompt：断句指纹不随检出换行变化。
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    internal static IEnumerable<SplitGroup[]> Batches(IEnumerable<SplitGroup> groups)
    {
        List<SplitGroup> batch = [];
        int length = 0;
        foreach (var group in groups)
        {
            int size = SplitGroup.Length(group.Text);
            if (batch.Count > 0 && length + size > 500)
            {
                yield return batch.ToArray();
                batch.Clear();
                length = 0;
            }
            batch.Add(group);
            length += size;
        }
        if (batch.Count > 0) yield return batch.ToArray();
    }

    internal async Task<BatchDecision> RunAsync(SplitGroup[] batch, CancellationToken ct, string? correlationPrefix = null)
    {
        var item = LlmSchema.Object(new("id", LlmSchema.Integer()), format == SplitFormat.Ids
            ? new("cuts", LlmSchema.Array(LlmSchema.Integer())) : new("text", LlmSchema.String()));
        var schema = LlmSchema.Object(new LlmProperty("groups", LlmSchema.Array(item)));
        var timer = Stopwatch.StartNew();
        string correlation = Guid.NewGuid().ToString("N");
        if (correlationPrefix != null) correlation = correlationPrefix + "/" + correlation;
        Dictionary<int, GroupDecision> decisions = [];
        HashSet<int> lcsGroups = [];
        Dictionary<int, (int Matched, int Length)> fidelity = [];
        decimal? cost = 0;
        string error = "";
        string? blocked = null;
        HashSet<int?> ignored = [];
        for (int attempt = 0; attempt < 2 && decisions.Count < batch.Length; attempt++)
        {
            var pending = batch.Where(g => !decisions.ContainsKey(g.Id)).ToArray();
            var input = new StringBuilder().AppendLine($"原文建议 {options.SourceSoftLimit} 字，硬限 {options.SourceHardLimit} 字。").AppendLine(error);
            foreach (var g in pending)
            {
                var line = new StringBuilder(g.Text);
                if (format == SplitFormat.Ids)
                    for (int i = g.Candidates.Length - 1; i >= 0; i--)
                        line.Insert(g.Offsets[g.Candidates[i]], $"⟦#{i + 1}⟧");
                input.Append(g.Id).Append('\t').AppendLine(line.ToString());
            }
            try
            {
                var response = await client.GenerateJsonAsync(new(route, system, input.ToString(), 8192, LlmPurpose.Split, correlation) { Budget = budget },
                    schema, SplitJson.Default.SplitAnswers, ct);
                cost += response.Cost;
                var answers = (response.Value.Groups ?? []).ToLookup(a => a?.Id);
                var requested = pending.Select(g => (int?)g.Id).ToHashSet();
                ignored.UnionWith(answers.Select(a => a.Key).Where(id => !requested.Contains(id)));
                foreach (var group in pending)
                {
                    var matches = answers[group.Id].ToArray();
                    if (matches.Length != 1) continue;
                    int[] cuts;
                    bool exact = true, lcs = false;
                    if (format == SplitFormat.Ids)
                    {
                        if (matches[0].Cuts is not { } ids || ids.Any(i => i < 1 || i > group.Candidates.Length) ||
                            ids.Zip(ids.Skip(1)).Any(p => p.First >= p.Second)) continue;
                        cuts = ids.Select(i => group.Span.Start + group.Candidates[i - 1]).ToArray();
                    }
                    else
                    {
                        if (matches[0].Text is not { } answer) continue;
                        if (attempt == 0) fidelity[group.Id] = PipeAlignment.Fidelity(group.Text, answer);
                        bool valid = PipeAlignment.TryMap(group, answer, out cuts, out exact, out lcs);
                        if (lcs) lcsGroups.Add(group.Id);
                        if (!valid) continue;
                    }
                    decisions[group.Id] = new(group.Id, cuts, attempt == 0 && !lcs, lcsGroups.Contains(group.Id), false, attempt == 0 && exact);
                }
                error = "下列组缺失、重复或切点无效。每组返回一次，编号必须在组内且严格递增，插线格式必须完整复现原文。";
            }
            catch (Exception ex) when (ex is LlmFormatException or LlmTruncatedException)
            {
                cost = null; // 真实调用费用由逐次调用日志汇总。
                error = "上次响应未得到完整且合法的 JSON，请按结构重新返回。";
            }
            catch (LlmBlockedException ex)
            {
                blocked = ex.Reason;
                cost = null;
                break;
            }
        }
        var results = batch.Select(g =>
        {
            var decision = decisions.GetValueOrDefault(g.Id) ?? new(g.Id, [], false, lcsGroups.Contains(g.Id), true, false);
            var (matched, length) = fidelity.GetValueOrDefault(g.Id, (0, SplitGroup.Length(g.Text)));
            return decision with { RawMatched = matched, RawLength = length };
        });
        return new(results.ToArray(),
            timer.ElapsedMilliseconds, cost, correlation) { BlockedReason = blocked, IgnoredGroupIds = ignored.Order().ToArray() };
    }
}
