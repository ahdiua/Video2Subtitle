using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed class ProjectSession
{
    public Project? Project { get; private set; }
    public string? Video => Project?.VideoPath;
    public ProjectPaths? Paths { get; private set; }
    public ProjectStore? Store { get; private set; }
    public event Action? Changed;
    public Func<CancellationToken, Task>? FlushEditor { get; set; }
    public Func<Task>? BeforeSwitch { get; set; }
    public bool IsOpening { get; private set; }
    public event Action? OpeningChanged;

    public async Task OpenAsync(string video, AppSettings settings, CancellationToken ct)
    {
        IsOpening = true;
        OpeningChanged?.Invoke();
        try
        {
            if (FlushEditor != null) await FlushEditor(ct);
            var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
            var project = await Task.Run(() => store.OpenOrCreateAsync(video, ct), ct);
            var paths = store.GetPaths(project);
            // 在切换前记录：取消时不会出现已切换却报失败的情况
            await ProjectOverview.MarkOpenedAsync(paths, ct);
            if (BeforeSwitch != null) await BeforeSwitch();
            Store = store;
            Paths = paths;
            Refresh(project);
        }
        finally { IsOpening = false; OpeningChanged?.Invoke(); }
    }

    public void Refresh(Project project)
    {
        Project = project;
        Changed?.Invoke();
    }
}
