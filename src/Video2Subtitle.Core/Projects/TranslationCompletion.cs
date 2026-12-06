using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Projects;

public sealed partial class ProjectTranslation
{
    // 实时阶段的既有指纹已经覆盖模型、原文、时间、人工接管、参考和本地写回规则。
    internal static string CompletionHash(Project project, Cue[] cues, FilmBible bible, LlmRoute route, SegmentationOptions timing)
    {
        var o = project.Options;
        bool normalize = ChineseTextReview.IsChinese(o.TargetLanguage) && timing.NormalizeChinesePunctuation;
        var template = TranslationText.Prompt(o.Preset == Preset.Anime ? "anime" : "lecture");
        var system = RenderPrompt(template, o.TargetLanguage, bible, timing.TranslationLimit, normalize);
        return TranslationText.Hash(Inputs(cues, route, system, timing, normalize), TranslationJson.Default.TranslationInputs);
    }

    internal static async Task<bool> IsCompleteAsync(Project project, ProjectPaths paths, Cue[] cues, FilmBible bible,
        LlmRoute route, SegmentationOptions timing, bool checkLegacyReceipts, CancellationToken ct)
        => !cues.Any(IsMissing) && await MatchesInputsAsync(project, paths, cues, bible, route, timing, checkLegacyReceipts, ct);

    internal static bool IsMissing(Cue c) => c.Flags.HasFlag(CueFlags.IncompleteTranslation) ||
        !Translator.HasEditedTranslation(c) && string.IsNullOrWhiteSpace(c.Translation);

    internal static async Task<bool> MatchesInputsAsync(Project project, ProjectPaths paths, Cue[] cues, FilmBible bible,
        LlmRoute route, SegmentationOptions timing, bool checkLegacyReceipts, CancellationToken ct)
    {
        if (project.Stages.GetValueOrDefault(StageName.Translate) is not { Status: StageStatus.Done, InputHash: { } hash } state) return false;
        var folder = Path.Combine(paths.DirectoryPath, "batch");
        string? common = state.TranslationInputHash ?? (hash.StartsWith("batch-write-", StringComparison.Ordinal) ? null : hash);
        if (common != null)
        {
            if (common != CompletionHash(project, cues, bible, route, timing)) return false;
            if (state.EditorFinalized || !checkLegacyReceipts || BatchReceiptCompatibility.Files(folder).Length == 0) return true;
        }

        // 旧写回指纹含运行 ID。用收据还原它，不能仅凭前缀或“已有译文”认作完成。
        var o = project.Options;
        bool chinese = ChineseTextReview.IsChinese(o.TargetLanguage);
        string template = TranslationText.Prompt(o.Preset == Preset.Anime ? "anime" : "lecture");
        string system = RenderBatchPrompt(template, o.TargetLanguage, bible, timing.TranslationLimit, chinese && timing.NormalizeChinesePunctuation);
        string identity = CloudIdentity(cues, system, route, ct);
        var runs = await ReadRunsAsync(folder, ct);
        if (runs.Any(s => IsOutstanding(s.Run))) return false;
        var receipt = runs.Select(s => s.Run).FirstOrDefault(r => r.CloudHash == identity || r.AppliedCloudHash == identity);
        var legacy = await VerifiedLegacyAsync(BatchReceiptCompatibility.Files(folder), receipt, identity, ct);
        if (common != null) return true;
        receipt ??= legacy;
        if (receipt == null)
        {
            // 缺少 v2 收据时只取归档目录名中的运行 ID，再核对整个写回指纹。
            string archive = Path.Combine(folder, "v2");
            if (Directory.Exists(archive))
            {
                foreach (string dir in Directory.EnumerateDirectories(archive, $"translate-{identity}-*"))
                {
                    ct.ThrowIfCancellationRequested();
                    string runId = Path.GetFileName(dir).Split('-')[^1];
                    if (Guid.TryParseExact(runId, "N", out _) && !File.Exists(dir + ".json") &&
                        WriteFingerprint(identity, runId, cues, timing, chinese) == hash) return true;
                }
            }
            if (runs.Length == 0 && (!Directory.Exists(archive) || !Directory.EnumerateDirectories(archive, "translate-*").Any()))
                throw new InvalidDataException("缺少核对旧版批量译文所需的本地收据和轮次归档，请恢复项目的 batch 目录。可以用 v2s export 导出现有字幕。");
            return false;
        }
        if (!receipt.Committed) return false;
        return WriteFingerprint(identity, receipt.RunId, cues, timing, chinese) == hash ||
            receipt.AppliedCloudHash == identity && WriteFingerprint(receipt.Hash, receipt.RunId, cues, timing, chinese) == hash;
    }
}
