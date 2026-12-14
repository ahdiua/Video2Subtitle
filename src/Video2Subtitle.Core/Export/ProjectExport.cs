using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Workspace;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Export;

public enum SubtitleFormat { Ass, Srt, Both }
public sealed record ExportOptions(SubtitleLayout? Layout = null, string? Style = null, SubtitleFormat Format = SubtitleFormat.Ass,
    string? Out = null, bool Overwrite = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HideAnnotations { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SrtAnnotations { get; init; }
}
public sealed record ExportResult(string[] Files, bool Skipped)
{
    public IReadOnlyList<AssFontUsage> Fonts { get; init; } = [];
}
internal sealed record ExportInputs(string CuesHash, SubtitleLayout Layout, string Preset, AssStyle Style, string[] Paths,
    int Width, int Height, int TranslationLimit, string SourceLanguage, string TargetLanguage, int Version)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HideAnnotations { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SrtAnnotations { get; init; }
}

internal sealed class ExportConfirmationRequired(IReadOnlyDictionary<string, string> conflicts)
    : InvalidOperationException(UiCulture.Format(Messages.ConfirmReplacingSubtitles, string.Join(Environment.NewLine, conflicts.Keys)))
{
    internal IReadOnlyDictionary<string, string> Conflicts => conflicts;
}

public sealed class ProjectExport(ProjectStore store, AppSettings settings)
{
    internal Action<string>? BeforeCommit { get; init; }
    internal string? ExpectedCuesHash { get; init; }
    internal Task<ExportResult> ExportEditorAsync(string video, ExportOptions options, string fileHash, CancellationToken ct) =>
        ExportEditorAsync(video, options, fileHash, null, ct);

    internal async Task<ExportResult> ExportEditorAsync(string video, ExportOptions options, string fileHash,
        IReadOnlyDictionary<string, string>? confirmed, CancellationToken ct)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var pipeline = ProjectStore.Lock(paths, ".pipeline.lock");
        using var manifest = ProjectStore.Lock(paths);
        using var subtitles = await ProjectStore.LockCueFileAsync(paths, ct);
        var project = await store.ReadSegmentedAsync(file, paths, ct);
        if (!File.Exists(paths.Cues) || await Editing.EditorStore.FileHashAsync(paths.Cues, ct) != fileHash)
            throw new Editing.EditorConflictException();
        options = options with { Style = StylePreset(project.Options, settings, options) };
        project.Options = project.Options with { Layout = options.Layout, ExportFormat = options.Format,
            HideAnnotations = options.HideAnnotations, SrtAnnotations = options.SrtAnnotations };
        return await ExportLockedAsync(project, options, true, null, confirmed, ct);
    }
    public async Task<ExportResult> RunAsync(string video, ExportOptions options, bool force = false, CancellationToken ct = default)
    {
        var source = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.ReadSegmentedAsync(source, paths, ct);
        return await ExportLockedAsync(project, options, force, null, null, ct);
    }

    public async Task<ExportResult> ReexportAsync(string video, PipelineOptions options, RunPlan reviewed, CancellationToken ct)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var pipeline = ProjectStore.Lock(paths, ".pipeline.lock");
        using var manifest = ProjectStore.Lock(paths);
        using var subtitles = await ProjectStore.LockCueFileAsync(paths, ct);
        RunPlan current;
        try { current = await new RunPlanner(store, settings).PlanAsync(video, options, ct); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        { throw new InvalidOperationException(RunPlan.ChangedMessage, ex); }
        if (reviewed.First is not (null or StageName.Export) || current.First is not (null or StageName.Export) ||
            reviewed.CuesHash == null || reviewed.CuesHash != current.CuesHash)
            throw new InvalidOperationException(RunPlan.ChangedMessage);
        var project = await store.ReadSegmentedAsync(file, paths, ct);
        project.Options = ProjectStages.EffectiveOptions(project, options);
        var result = await ExportLockedAsync(project, options.Export ?? new(), true, reviewed.CuesHash, null, ct);
        if (project.ForcedRun != null)
        {
            project.ForcedRun = null;
            await store.SaveLockedAsync(project, CancellationToken.None);
        }
        return result;
    }

    private async Task<ExportResult> ExportLockedAsync(Project project, ExportOptions options, bool force, string? reviewedCues,
        IReadOnlyDictionary<string, string>? confirmed, CancellationToken ct)
    {
        var cues = await store.ReadCuesAsync(project, ct);
        string cuesHash = CuesHash(cues);
        if (reviewedCues != null && reviewedCues != cuesHash) throw new InvalidOperationException(RunPlan.ChangedMessage);
        if (ExpectedCuesHash != null && ExpectedCuesHash != cuesHash)
            throw new InvalidOperationException(Messages.SubtitlesChangedAfterTranslationExportStoppedRunV);
        var catalog = options.Format != SubtitleFormat.Srt ? InstalledFontCatalog.SystemFonts() : null;
        var inputs = Inputs(project, settings, options, cuesHash, catalog);
        var files = inputs.Paths;
        string hash = InputHash(inputs);
        var (observed, current) = await InspectOutputsAsync(project, inputs, hash, store.IgnorePathCase, ct);
        if (!force && current)
        {
            if (RecordStyle()) await store.SaveLockedAsync(project, ct);
            return Result(true);
        }
        // 确认期间不持锁。重进时重新检查所有目标，确认只对当时的路径和内容有效。
        var conflicts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in files)
            if (observed[file] is { } digest && project.ExportedFileHashes.GetValueOrDefault(file) != digest)
                conflicts.Add(file, digest);
        if (!options.Overwrite && confirmed != null && conflicts.Any(p => confirmed.GetValueOrDefault(p.Key) != p.Value))
            throw new ExportConfirmationRequired(conflicts);

        return await store.RunStageAsync(project, StageName.Export, hash, async token =>
        {
            if (!options.Overwrite && confirmed == null && conflicts.Keys.FirstOrDefault() is { } conflict)
                throw Refuse(conflict, project.ExportedFileHashes.ContainsKey(conflict)
                    ? Messages.ThisSubtitleFileWasEditedAfterExport : Messages.ThisFileWasNotExportedByThisProject);
            foreach (string file in files)
                await WriteOutputAsync(project, file, Encoding.UTF8.GetBytes(Render(file, token)), observed[file], conflicts.ContainsKey(file), token);
            RecordStyle();
            return Result(false);
        }, ct);

        bool RecordStyle()
        {
            if (options.Style == null || project.Options.Style == inputs.Preset) return false;
            project.Options = project.Options with { Style = inputs.Preset };
            return true;
        }

        ExportResult Result(bool skipped) => new(files, skipped)
        {
            // 查不到本机字体时不作说明，否则每个推荐字体都会被误报为“未安装”。
            Fonts = catalog is not { Known: true } ? [] : AssStyle.Load(inputs.Preset).DescribeFonts(inputs.Layout,
                AssWriter.IsJapanese(inputs.SourceLanguage, cues, true), AssWriter.IsJapanese(inputs.TargetLanguage, cues, false), catalog)
        };

        string Render(string file, CancellationToken token) => IsAss(file)
            ? AssWriter.Write(cues, project.Media, inputs.Layout, inputs.Style, inputs.TranslationLimit, inputs.SourceLanguage, inputs.TargetLanguage, token, !options.HideAnnotations)
            : SrtWriter.Write(cues, inputs.Layout, token, options.SrtAnnotations && !options.HideAnnotations);
    }

    internal static async Task<(Dictionary<string, string?> Observed, bool Current)> InspectOutputsAsync(Project project,
        ExportInputs inputs, string hash, bool ignorePathCase, CancellationToken ct)
    {
        var files = inputs.Paths;
        var state = project.Stages.GetValueOrDefault(StageName.Export);
        var recorded = new Dictionary<string, string>(project.ExportedFileHashes,
            ignorePathCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        project.ExportedFileHashes = recorded;
        // 1f 的数组没有路径。旧输入指纹包括有序输出路径，只有完全匹配才可绑定旧摘要。
        if (project.ExportContentHashes is { } legacy && legacy.Length == files.Length &&
            state is { Status: StageStatus.Done } && state.InputHash == InputHash(inputs with { Version = 1 }))
        {
            for (int i = 0; i < files.Length; i++) recorded.TryAdd(files[i], legacy[i]);
            project.ExportContentHashes = null;
        }
        var observed = new Dictionary<string, string?>();
        try
        {
            foreach (string file in files) observed[file] = await ExistingHashAsync(file, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw OutputError(ex);
        }
        return (observed, state is { Status: StageStatus.Done } && state.InputHash == hash &&
            files.All(f => observed[f] != null && recorded.GetValueOrDefault(f) == observed[f]));
    }

    internal static string StylePreset(ProjectOptions project, AppSettings settings, ExportOptions options) =>
        options.Style ?? project.Style ?? settings.StylePreset;

    internal static ExportInputs Inputs(Project project, AppSettings settings, ExportOptions options, string cuesHash,
        InstalledFontCatalog? catalog = null)
    {
        var files = OutputFiles(project.VideoPath, options);
        string preset = StylePreset(project.Options, settings, options);
        var style = AssStyle.Load(preset);
        // 只导出 SRT 时不看本机字体，装卸字体不应让 SRT 显示为需要重新导出。
        if (options.Format != SubtitleFormat.Srt) style = style.ResolveFonts(catalog);
        var layout = StageApplicability.EffectiveLayout(project.Options, settings, options);
        int limit = (project.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture).TranslationLimit;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return new ExportInputs(cuesHash, layout, preset, style, files, project.Media.Width, project.Media.Height,
            limit, project.Options.SourceLanguage, project.Options.TargetLanguage, 2)
        {
            HideAnnotations = options.HideAnnotations && options.Format != SubtitleFormat.Srt,
            SrtAnnotations = options.SrtAnnotations && !options.HideAnnotations && options.Format != SubtitleFormat.Ass
        };
    }

    private async Task WriteOutputAsync(Project project, string file, byte[] bytes, string? observed, bool keepBackup, CancellationToken ct)
    {
        string? backup = null;
        try
        {
            await AtomicJson.WriteFileAsync(file, stream => stream.WriteAsync(bytes, ct).AsTask(), Commit, ct);
            project.ExportedFileHashes[file] = Convert.ToHexStringLower(SHA256.HashData(bytes));
            // 两种格式分别提交收据，第二份失败时仍可安全续跑。
            await store.SaveLockedAsync(project, CancellationToken.None);
            if (backup == null) return;
            if (await ExistingHashAsync(backup, CancellationToken.None) != observed)
                throw new InvalidOperationException(UiCulture.Format(Messages.AConflictOccurredWhileReplacingThePreviousVersion, file, backup));
            if (!keepBackup) File.Delete(backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw OutputError(ex, backup);
        }

        void Commit(string temp)
        {
            BeforeCommit?.Invoke(file);
            if (observed == null)
            {
                try { File.Move(temp, file, false); }
                catch (IOException) when (File.Exists(file)) { throw Refuse(file, Messages.AnotherFileAppearedAfterVerificationTheOriginalWas); }
                return;
            }
            // 备份直接使用冲突文件名，进程即使在核对前终止也能找回原件。
            backup = Path.Combine(Path.GetDirectoryName(file)!,
                $"{Path.GetFileNameWithoutExtension(file)}.v2s-conflict-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}{Path.GetExtension(file)}");
            File.Replace(temp, file, backup, ignoreMetadataErrors: true);
        }
    }

    internal static string[] OutputFiles(string video, ExportOptions options)
    {
        string[] extensions = options.Format switch
        {
            SubtitleFormat.Ass => [".ass"], SubtitleFormat.Srt => [".srt"], SubtitleFormat.Both => [".ass", ".srt"],
            _ => throw new ArgumentException(Messages.UnknownSubtitleFormatSelectAssSrtOrBoth)
        };
        string path = Path.GetFullPath(video);
        string? explicitExtension = null;
        if (options.Out != null)
        {
            string output = Path.GetFullPath(options.Out);
            string ext = Path.GetExtension(output);
            if (Directory.Exists(output) || Path.EndsInDirectorySeparator(output) || ext.Length == 0 && !File.Exists(output))
                path = Path.Combine(output, Path.GetFileName(video));
            else if (extensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                path = output;
                explicitExtension = ext;
            }
            else throw new ArgumentException(Messages.TheOutExtensionMustMatchFormatYouCan);
        }
        string[] files = extensions.Select(ext => ext.Equals(explicitExtension, StringComparison.OrdinalIgnoreCase)
            ? path : Path.ChangeExtension(path, ext)).ToArray();
        if (files.Contains(Path.GetFullPath(video), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException(Messages.TheOutputSubtitlePathMatchesTheInputVideo);
        return files;
    }

    private static bool IsAss(string file) => Path.GetExtension(file).Equals(".ass", StringComparison.OrdinalIgnoreCase);

    internal static string CuesHash(Cue[] cues) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cues, V2sJsonContext.Default.CueArray)));

    internal static string InputHash(ExportInputs inputs) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs, ExportJson.Default.ExportInputs)));

    private static async Task<string?> ExistingHashAsync(string file, CancellationToken ct)
    {
        try
        {
            await using var input = File.OpenRead(file);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static bool RequiresOverwrite(InvalidOperationException error) => error.Data.Contains(nameof(ExportOptions.Overwrite));

    private static InvalidOperationException Refuse(string file, string reason)
    {
        var error = new InvalidOperationException(UiCulture.Format(Messages.UseOverwriteToConfirmOrChooseAnotherPath, file, reason));
        error.Data[nameof(ExportOptions.Overwrite)] = true;
        return error;
    }

    private static IOException OutputError(Exception ex, string? backup = null) =>
        new(UiCulture.Format(Messages.CouldnTExportSubtitlesCheckFolderPermissionsAnd, ex.Message) +
            (backup != null && File.Exists(backup) ? UiCulture.Format(Messages.ThePreviousFileWasSavedAt, backup) : ""), ex);
}
