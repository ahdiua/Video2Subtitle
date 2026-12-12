using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Translation;

internal static class AnalysisContext
{
    internal const string VideoLabelPrompt =
        "输入第一行是视频文件名（含上两级文件夹），可能透露作品名、季数和集数，可用来判断是哪部作品；字幕组、分辨率、编码等标签与内容无关。台词里出现过的有名有姓的人物都要记录，不要遗漏。";

    internal const string WebSearchPrompt =
        "如果能确定作品，用搜索查证人物和术语在目标语言里的通行译名（优先官方正版译名，其次最常见的字幕组译名），以及语音识别可能听错的专有名词的正确写法。最多搜索 8 次，只查拿不准的，不要逐个查。查到的依据在 notes 或 note 里用一句话写明（例如“官方译名”“通行译名”），没查到的照常按台词判断。";

    internal static bool SupportsWebSearch(LlmRoute route) =>
        route.Provider is LlmProvider.Vertex or LlmProvider.AiStudio or LlmProvider.OpenRouter or LlmProvider.Antigravity
            or LlmProvider.ClaudeCode or LlmProvider.Codex;

    internal static string BuildSystem(string basePrompt, bool webSearch)
    {
        string text = basePrompt.TrimEnd('\n') + "\n\n" + VideoLabelPrompt;
        return webSearch ? text + "\n\n" + WebSearchPrompt : text;
    }

    internal static string BuildUser(string videoLabel, string part) =>
        string.IsNullOrEmpty(videoLabel) ? part : $"视频文件：{videoLabel}\n\n{part}";

    // 提取“最多两级上级文件夹名 + 文件名”，用 / 连接；跳过根路径和用户目录及其祖先，避免泄露用户名。
    internal static string VideoLabel(string videoPath, string? userProfile)
    {
        if (string.IsNullOrEmpty(videoPath)) return "";
        string normalized = NormalizeSeparators(videoPath);
        string fileName = Path.GetFileName(normalized);
        if (string.IsNullOrEmpty(fileName)) return videoPath;
        HashSet<string>? excluded = ExcludedDirectories(userProfile);
        List<string> folders = [];
        string? dir = Path.GetDirectoryName(normalized);
        while (!string.IsNullOrEmpty(dir) && folders.Count < 2)
        {
            // Path.GetDirectoryName 对驱动器根（E:\）、UNC 根（\\server\share）和根目录（/）返回 null。
            string? parent = Path.GetDirectoryName(dir);
            if (parent == null) break;
            string trimmed = Path.TrimEndingDirectorySeparator(dir);
            if (excluded == null || !excluded.Contains(trimmed))
            {
                string name = Path.GetFileName(trimmed);
                if (!string.IsNullOrEmpty(name)) folders.Add(name);
            }
            dir = parent;
        }
        folders.Reverse();
        folders.Add(fileName);
        return string.Join('/', folders);
    }

    private static HashSet<string>? ExcludedDirectories(string? userProfile)
    {
        if (string.IsNullOrWhiteSpace(userProfile)) return null;
        string normalized = Path.TrimEndingDirectorySeparator(NormalizeSeparators(userProfile.Trim()));
        if (string.IsNullOrEmpty(normalized)) return null;
        // 与 Path.GetDirectoryName 对齐规范化（折叠中间重复分隔符）。
        normalized = Path.GetDirectoryName(Path.Combine(normalized, "_")) ?? normalized;
        HashSet<string> excluded = new(StringComparer.OrdinalIgnoreCase);
        string? current = normalized;
        while (!string.IsNullOrEmpty(current))
        {
            excluded.Add(Path.TrimEndingDirectorySeparator(current));
            current = Path.GetDirectoryName(current);
        }
        return excluded;
    }

    private static string NormalizeSeparators(string path) =>
        Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
            ? path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            : path;
}
