using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ReleaseWorkflowTests
{
    [Fact]
    public void OnlyTagPushUsesTagVersionAndPublishesRelease()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Video2Subtitle.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        string workflow = File.ReadAllText(Path.Combine(root.FullName, ".github", "workflows", "release.yml"));
        Assert.Contains("if: github.event_name == 'push' && github.ref_type == 'tag'", workflow);
        Assert.Contains("$env:GITHUB_EVENT_NAME -eq 'push' ? $env:GITHUB_REF_NAME.TrimStart('v') : $env:INPUT_VERSION", workflow);
    }
}
