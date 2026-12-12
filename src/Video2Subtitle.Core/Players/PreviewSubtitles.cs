using System.Text;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Players;

public sealed class PreviewSubtitles
{
    private static long sequence;
    private readonly EditorAutosave writer;
    private readonly Func<CancellationToken, Task> reload;
    private sealed record Draft(Project Project, AppSettings Settings, ExportOptions Options, Cue[] Cues);
    private Draft? current;
    public string Path { get; }
    public event Action<Exception>? Failed;

    public PreviewSubtitles(ProjectPaths paths, Func<CancellationToken, Task> reload)
    {
        this.reload = reload;
        Path = System.IO.Path.Combine(paths.DirectoryPath, $"preview-{Environment.ProcessId}-{Interlocked.Increment(ref sequence)}.ass");
        writer = new(WriteAsync, TimeSpan.FromMilliseconds(300));
        writer.Failed += e => Failed?.Invoke(e);
    }
    public void Update(Project p, AppSettings settings, ExportOptions options, Cue[] cues)
    {
        current = new(p, settings, options, cues);
        writer.Changed();
    }
    public Task FlushAsync(CancellationToken ct) => writer.FlushAsync(ct);

    /// <summary>
    /// 预览字幕整体提前的毫秒数。mpv 精确跳转会停在比目标早 5 ms 以内的帧上，ASS 时间又按百分秒四舍五入（最多晚 5 ms），
    /// 选中一行后停在起点时可能恰好早于字幕出现。提前 10 ms 后该帧一定落在字幕内，播放时看不出差别；导出不受影响。
    /// </summary>
    internal const long LeadMs = 10;

    internal static Cue[] Lead(Cue[] cues) =>
        [.. cues.Select(c => c with
        {
            StartMs = Math.Max(0, c.StartMs - LeadMs), EndMs = Math.Max(0, c.EndMs - LeadMs),
            Annotation = c.Annotation is { } note ? note with
            {
                StartMs = note.StartMs is long start ? Math.Max(0, start - LeadMs) : null,
                EndMs = note.EndMs is long end ? Math.Max(0, end - LeadMs) : null
            } : null
        })];

    private async Task WriteAsync(CancellationToken ct)
    {
        if (current is not { } d) return;
        await Task.Run(async () =>
        {
            var input = ProjectExport.Inputs(d.Project, d.Settings, d.Options, ProjectExport.CuesHash(d.Cues));
            string ass = AssWriter.Write(Lead(d.Cues), d.Project.Media, input.Layout, input.Style, input.TranslationLimit,
                input.SourceLanguage, input.TargetLanguage, ct, !d.Options.HideAnnotations);
            await AtomicJson.WriteRawAsync(Path, Encoding.UTF8.GetBytes(ass), ct);
        }, ct);
        if (current != null) await reload(ct);
    }

    public async Task CloseAsync()
    {
        current = null;
        await writer.FlushAsync(CancellationToken.None);
        await Task.Run(() => File.Delete(Path));
    }
}

public static class PlaybackEditing
{
    public static Cue? Follow(IEnumerable<Cue> cues, PlayerState player, bool follow, TimeSpan sinceEdit) =>
        follow && player.Connected && !player.Paused && sinceEdit >= TimeSpan.FromSeconds(2)
            ? cues.LastOrDefault(c => c.StartMs <= player.PositionMs && player.PositionMs < c.EndMs) : null;

    public static Cue SetBoundary(Cue cue, long ms, bool start, long duration) =>
        CueEditing.Timing(cue, start ? ms : cue.StartMs, start ? cue.EndMs : ms, duration);
}
