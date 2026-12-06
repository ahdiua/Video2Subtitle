namespace Video2Subtitle.App.Services;

internal sealed class PageNavigation
{
    public event Action<string, string?>? Requested;
    public void Project() => Requested?.Invoke("project", null);
    public void Editor(string search) => Requested?.Invoke("editor", search);
}
