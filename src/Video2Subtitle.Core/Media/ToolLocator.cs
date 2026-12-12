using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Media;

public sealed class ToolLocator
{
    private readonly AppSettings settings;
    private readonly PlayerLocations locations;

    public ToolLocator(AppSettings settings) : this(settings, PlayerLocations.SystemLocations) { }

    internal ToolLocator(AppSettings settings, PlayerLocations locations) =>
        (this.settings, this.locations) = (settings, locations);

    internal static bool IsMpvNet(string path) =>
        Path.GetFileName(path).Equals("mpvnet.exe", StringComparison.OrdinalIgnoreCase);

    internal static bool IsMpvNetConsole(string path) =>
        Path.GetFileName(path).Equals("mpvnet.com", StringComparison.OrdinalIgnoreCase);

    internal static string ConsolePathError => Messages.SelectMpvnetExeForExternalPreviewMpvnetCom;

    public string? Find(string name)
    {
        var configured = name switch
        {
            "ffmpeg" => settings.FfmpegPath,
            "ffprobe" => settings.FfprobePath,
            "mpv" => settings.MpvPath,
            "agy" => settings.Antigravity.AgyPath,
            "claude" => settings.ClaudeCode.ClaudePath,
            "codex" => settings.Codex.CodexPath,
            _ => throw new ArgumentException(Messages.UnknownTool, nameof(name))
        };
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try { return Path.GetFullPath(configured.Trim().Trim('"')); }
            catch (Exception ex) when (name is "agy" or "claude" or "codex" && ex is ArgumentException or NotSupportedException or PathTooLongException)
            { return null; }
        }
        return InstalledCandidates(name).FirstOrDefault();
    }

    internal IEnumerable<string> InstalledCandidates(string name)
    {
        string file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var candidates = locations.PathDirectories.Select(dir => Path.Combine(dir, file));
        if (name == "mpv")
            candidates = candidates.Concat(locations.MpvInstallDirectories().Select(dir => Path.Combine(dir, "mpv.exe")));
        if (name == "agy" && locations.LocalAppData is { } local)
            candidates = candidates.Append(Path.Combine(local, "agy", "bin", "agy.exe"));
        // 官方安装脚本装到 ~/.local/bin，从开始菜单启动的 App 可能还没拿到更新后的 PATH
        if (name == "codex" && locations.LocalAppData is { } appData)
            candidates = candidates.Append(Path.Combine(appData, "Programs", "OpenAI", "Codex", "bin", file));
        if (name is "claude" or "codex" or "agy" && locations.UserHome is { } home)
            candidates = candidates.Append(Path.Combine(home, ".local", "bin", file));
        return candidates.Where(File.Exists).Select(Path.GetFullPath);
    }

    internal string Require(string name)
    {
        var path = Find(name);
        return File.Exists(path) ? path : throw new FileNotFoundException(UiCulture.Format(Messages.ExecutableNotFound2, name), path);
    }
}
