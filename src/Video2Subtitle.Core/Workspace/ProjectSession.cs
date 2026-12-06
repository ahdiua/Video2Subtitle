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

    public async Task OpenAsync(string video, AppSettings settings, CancellationToken ct)
    {
        var store = new ProjectStore(settings, new MediaProbe(new(settings), new ProcessRunner()));
        var project = await Task.Run(() => store.OpenOrCreateAsync(video, ct), ct);
        Store = store;
        Paths = store.GetPaths(project);
        Refresh(project);
    }

    public void Refresh(Project project)
    {
        Project = project;
        Changed?.Invoke();
    }
}
