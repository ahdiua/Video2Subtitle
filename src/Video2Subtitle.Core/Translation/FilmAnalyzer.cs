using System.Text;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Translation;

internal sealed class FilmAnalyzer(ILlmClient client, LlmRoute route, string prompt, LlmCostBudget? budget,
    string videoLabel = "", bool webSearch = false)
{
    // 含 id、时间码和换行。常规两小时电影通常可以整片发送。
    internal const int CharacterLimit = 96_000;
    internal static LlmSchema Schema { get; } = LlmSchema.Object(
        new("synopsis", LlmSchema.String()), new("tone", LlmSchema.String()),
        new("characters", LlmSchema.Array(LlmSchema.Object(new("src", LlmSchema.String()), new("zh", LlmSchema.String()),
            new("gender", LlmSchema.String()), new("notes", LlmSchema.String())))),
        new("terms", LlmSchema.Array(LlmSchema.Object(new("src", LlmSchema.String()), new("zh", LlmSchema.String()),
            new("note", LlmSchema.String())))));

    internal static IEnumerable<string> Parts(Cue[] cues, int limit)
    {
        var part = new StringBuilder();
        foreach (var cue in cues.OrderBy(c => c.StartMs))
        {
            string header = FormattableString.Invariant($"{cue.Id}\t{cue.StartMs / 60000:D2}:{cue.StartMs / 1000 % 60:D2}\t");
            string source = cue.Source.ReplaceLineEndings(" ");
            if (part.Length > 0 && (long)part.Length + header.Length + source.Length + 1 > limit)
            {
                yield return part.ToString();
                part.Clear();
            }
            part.Append(header);
            foreach (var rune in source.EnumerateRunes())
            {
                if (part.Length + rune.Utf16SequenceLength + 1 > limit)
                {
                    yield return part.ToString();
                    part.Clear().Append(header);
                }
                part.Append(rune);
            }
            part.Append('\n');
        }
        if (part.Length > 0) yield return part.ToString();
    }

    internal Action<int, int>? PartProgress { get; init; }

    internal async Task<FilmBible> AnalyzeAsync(string[] parts, string correlationPrefix, CancellationToken ct)
    {
        bool useSearch = webSearch && AnalysisContext.SupportsWebSearch(route);
        string system = AnalysisContext.BuildSystem(prompt, useSearch);
        List<AnalysisAnswer> answers = [];
        for (int i = 0; i < parts.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            TranslationText.CheckBudget(budget, route);
            var request = new LlmRequest(route, system, AnalysisContext.BuildUser(videoLabel, parts[i]), 32768, LlmPurpose.Analyze,
                $"{correlationPrefix}/analyze/{i + 1}") { Budget = budget, WebSearch = useSearch };
            var result = await client.GenerateJsonAsync(request, Schema, TranslationJson.Default.AnalysisAnswer, ct);
            answers.Add(result.Value);
            PartProgress?.Invoke(i + 1, parts.Length);
        }
        return Merge(answers);
    }

    internal static FilmBible Merge(IReadOnlyList<AnalysisAnswer> answers)
    {
        static string Join(IEnumerable<string> values) => string.Join("\n",
            values.Select(s => s.Trim()).Where(s => s.Length != 0).Distinct(StringComparer.Ordinal));
        var characters = answers.SelectMany(a => a.Characters).GroupBy(c => c.Src.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new Character(g.Key, g.First().Zh, g.Select(c => c.Gender).FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(s) && s != "未知") ?? "未知", Join(g.Select(c => c.Notes))));
        var terms = answers.SelectMany(a => a.Terms).GroupBy(t => t.Src.Trim(), StringComparer.Ordinal)
            .Select(g => new Term(g.Key, g.First().Zh, Join(g.Select(t => t.Note))));
        return new(Join(answers.Select(a => a.Synopsis)), Join(answers.Select(a => a.Tone)),
            characters.ToArray(), terms.ToArray());
    }
}
