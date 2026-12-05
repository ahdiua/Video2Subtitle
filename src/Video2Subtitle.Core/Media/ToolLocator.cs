using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Media;

public sealed class ToolLocator
{
    private readonly AppSettings settings;
    private readonly string defaultMpv;
    private readonly string? searchPath;

    public ToolLocator(AppSettings settings) : this(settings,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "mpv-AnimeJaNai", "mpv.exe"), Environment.GetEnvironmentVariable("PATH")) { }

    internal ToolLocator(AppSettings settings, string defaultMpv, string? searchPath) =>
        (this.settings, this.defaultMpv, this.searchPath) = (settings, defaultMpv, searchPath);

    public string? Find(string name)
    {
        var configured = name switch
        {
            "ffmpeg" => settings.FfmpegPath,
            "ffprobe" => settings.FfprobePath,
            "mpv" => settings.MpvPath,
            _ => throw new ArgumentException("未知工具", nameof(name))
        };
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        if (name == "mpv" && File.Exists(defaultMpv))
            return defaultMpv;

        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        return (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(dir => Path.Combine(dir.Trim('"'), file)).Where(File.Exists).Select(Path.GetFullPath).FirstOrDefault();
    }

    internal string Require(string name)
    {
        var path = Find(name);
        return File.Exists(path) ? path : throw new FileNotFoundException($"未找到 {name} 可执行文件", path);
    }
}
