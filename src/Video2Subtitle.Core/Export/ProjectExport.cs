using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Export;

public enum SubtitleFormat { Ass, Srt, Both }
public sealed record ExportOptions(SubtitleLayout? Layout = null, string? Style = null, SubtitleFormat Format = SubtitleFormat.Ass,
    string? Out = null, bool Overwrite = false);
public sealed record ExportResult(string[] Files, bool Skipped);
internal sealed record ExportInputs(string CuesHash, SubtitleLayout Layout, string Preset, AssStyle Style, string[] Paths,
    int Width, int Height, int TranslationLimit, string SourceLanguage, string TargetLanguage, int Version);

public sealed class ProjectExport(ProjectStore store, AppSettings settings)
{
    public async Task<ExportResult> RunAsync(string video, ExportOptions options, bool force = false, CancellationToken ct = default)
    {
        var source = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await ProjectStore.ReadSegmentedAsync(source, paths, ct);
        var files = OutputFiles(source.FullName, options);
        string preset = options.Style ?? settings.StylePreset;
        var style = AssStyle.Load(preset);
        var layout = options.Layout ?? settings.Layout;
        if (!Enum.IsDefined(layout)) throw new ArgumentException("未知字幕布局。");
        int limit = (project.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture).TranslationLimit;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var cues = await store.ReadCuesAsync(project, ct);
        string cuesHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cues, V2sJsonContext.Default.CueArray)));
        var inputs = new ExportInputs(cuesHash, layout, preset, style, files, project.Media.Width, project.Media.Height,
            limit, project.Options.SourceLanguage, project.Options.TargetLanguage, 1);
        string hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs, ExportJson.Default.ExportInputs)));
        bool unchanged = !force && project.Stages.GetValueOrDefault(StageName.Export) is { Status: StageStatus.Done } state && state.InputHash == hash;
        if (unchanged && project.ExportContentHashes is { } saved && saved.Length == files.Length && files.All(File.Exists))
        {
            // 同一 --out 也可能被另一个项目导出的带标记字幕占用。
            bool current = true;
            try
            {
                for (int i = 0; i < files.Length; i++)
                {
                    await using var input = File.OpenRead(files[i]);
                    if (Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct)) == saved[i]) continue;
                    current = false;
                    break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { current = false; }
            if (current) return new(files, true);
        }
        return await store.RunStageAsync(project, StageName.Export, hash, async token =>
        {
            try
            {
                // 双格式先检查全部目标，避免遇到第二个手工字幕时已经替换了第一个。
                foreach (string file in files) await CanReplaceAsync(file, options.Overwrite, token);
                var hashes = new List<string>(files.Length);
                foreach (string file in files)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(Render(file, token));
                    await AtomicJson.WriteFileAsync(file, s => s.WriteAsync(bytes, token).AsTask(),
                        t => CanReplaceAsync(file, options.Overwrite, t), token);
                    hashes.Add(Convert.ToHexStringLower(SHA256.HashData(bytes)));
                }
                project.ExportContentHashes = hashes.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"无法写入字幕，请检查目录权限、文件占用，或用 --out 指定可写目录。{ex.Message}", ex);
            }
            return new ExportResult(files, false);
        }, ct);

        string Render(string file, CancellationToken token) => IsAss(file)
            ? AssWriter.Write(cues, project.Media, layout, style, limit, inputs.SourceLanguage, inputs.TargetLanguage, token)
            : SrtWriter.Write(cues, layout, token);
    }

    internal static string[] OutputFiles(string video, ExportOptions options)
    {
        string[] extensions = options.Format switch
        {
            SubtitleFormat.Ass => [".ass"], SubtitleFormat.Srt => [".srt"], SubtitleFormat.Both => [".ass", ".srt"],
            _ => throw new ArgumentException("未知字幕格式，可选 ass、srt 或 both。")
        };
        string path = Path.GetFullPath(video);
        if (options.Out != null)
        {
            string output = Path.GetFullPath(options.Out);
            string ext = Path.GetExtension(output);
            if (Directory.Exists(output) || Path.EndsInDirectorySeparator(output) || ext.Length == 0 && !File.Exists(output))
                path = Path.Combine(output, Path.GetFileName(video));
            else if (extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) path = output;
            else throw new ArgumentException("--out 的文件扩展名须与 --format 一致，也可以指定目录。");
        }
        string[] files = extensions.Select(ext => Path.ChangeExtension(path, ext)).ToArray();
        if (files.Contains(Path.GetFullPath(video), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("输出字幕路径与输入视频相同，请更换 --out。");
        return files;
    }

    private static bool IsAss(string file) => Path.GetExtension(file).Equals(".ass", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> CanReplaceAsync(string file, bool overwrite, CancellationToken ct)
    {
        if (!File.Exists(file)) return false;
        if (overwrite || await HasMarkerAsync(file, ct)) return true;
        throw new InvalidOperationException($"字幕文件“{file}”没有生成标记。确认要覆盖时请加 --overwrite。");
    }

    private static async Task<bool> HasMarkerAsync(string file, CancellationToken ct)
    {
        using var reader = File.OpenText(file);
        string? first = await reader.ReadLineAsync(ct);
        if (IsAss(file))
        {
            if (first == AssWriter.Marker) return true;
            if (first != "[Script Info]") return false;
            while (await reader.ReadLineAsync(ct) is { } line && !line.StartsWith('['))
                if (line == AssWriter.Marker) return true;
            return false;
        }
        if (first == SrtWriter.Marker) return await reader.ReadLineAsync(ct) == null;
        return first == "1" && await reader.ReadLineAsync(ct) is { } timing && timing.Contains(" --> ", StringComparison.Ordinal)
            && timing.EndsWith(" " + SrtWriter.Marker, StringComparison.Ordinal);
    }
}
