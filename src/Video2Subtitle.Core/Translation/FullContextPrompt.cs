using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Translation;

internal sealed class FullContextPrompt
{
    internal const string Instructions = "\n用户消息的「全片原文」按顺序列出整集台词，「已定译文」列出前面已经确定的译文。两者都是只读上下文，用来理解剧情、说话人、称呼和前后呼应，保持译名和语气一致。只翻译「本批请求」末尾 JSON 中的 items。";
    internal const string RequestMarker = "【本批请求】\n";
    private readonly StringBuilder history = new("【全片原文】\n");

    internal FullContextPrompt(Cue[] cues)
    {
        foreach (var cue in cues)
            history.Append(JsonSerializer.Serialize(Translator.Source(cue), TranslationText.Json.SourceLine)).Append('\n');
        history.Append("【已定译文】\n");
    }

    internal static int BatchSizeFor(int count) => (int)Math.Clamp(((long)count + 29) / 30, 40, 80);

    // 批内重试共用同一快照，补译和重放缓存都只在整批完成后推进前缀。
    internal string Snapshot() => history.ToString() + RequestMarker;

    internal void Append(Cue[] batch, SavedLine[] lines)
    {
        var placeholders = lines.Where(l => l.IsPlaceholder).Select(l => l.Id).ToHashSet();
        foreach (var cue in batch)
        {
            if (placeholders.Contains(cue.Id) || cue.Flags.HasFlag(CueFlags.IncompleteTranslation) ||
                string.IsNullOrWhiteSpace(cue.Translation)) continue;
            history.Append(JsonSerializer.Serialize(new(cue.Id, cue.Translation), TranslationText.Json.ConfirmedTranslation)).Append('\n');
        }
    }
}
