using System.Diagnostics;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Players;

public sealed record LibMpvInfo(string? Path, Version? ApiVersion, string Message)
{
    public bool Available => ApiVersion != null;
}

public sealed record PreviewMode(PlayerMode Mode, string Message)
{
    public static PreviewMode Select(PlayerMode requested, LibMpvInfo? library) =>
        requested == PlayerMode.Embedded && library is { Available: false }
            ? new(PlayerMode.External, UiCulture.Format(Messages.ExternalPreviewFallback, library.Message))
            : new(requested, "");
}

public static class LibMpv
{
    internal const string FileName = "libmpv-2.dll";
    private static IEnumerable<(string Directory, string Source)> Directories(AppSettings settings, PlayerLocations locations, string app)
    {
        var selected = settings.MpvPath?.Trim().Trim('"');
        if (File.Exists(selected))
            yield return (Path.GetDirectoryName(Path.GetFullPath(selected))!, Messages.ConfiguredExternalPlayer);
        foreach (var entry in locations.RegisteredMpvNet()) yield return entry;
        foreach (var dir in locations.PathDirectories)
            if (File.Exists(Path.Combine(dir, "mpvnet.exe"))) yield return (dir, UiCulture.Format(Messages.MpvNetSource, "PATH"));
        foreach (var dir in locations.InstallerDirectories("mpv.net")) yield return (dir, Messages.MpvNetInstallationFolder);
        foreach (var dir in locations.ScoopDirectories("mpv.net")) yield return (dir, UiCulture.Format(Messages.MpvNetSource, "Scoop"));
        foreach (var dir in locations.UserInstallDirectories("mpv-AnimeJaNai")) yield return (dir, UiCulture.Format(Messages.MpvNetSource, "AnimeJaNai"));
        foreach (var mpv in new ToolLocator(settings, locations).InstalledCandidates("mpv"))
            yield return (Path.GetDirectoryName(mpv)!, Messages.MpvExecutableFolder);
        yield return (app, Messages.ApplicationFolder);
        foreach (var dir in locations.PathDirectories) yield return (dir, "PATH");
    }

    private static string? ConfiguredFile(string? value, out string notice)
    {
        notice = "";
        if (string.IsNullOrWhiteSpace(value)) return null;
        string path = value.Trim().Trim('"');
        string? directory = null;
        if (Directory.Exists(path)) directory = path;
        else if (File.Exists(path))
        {
            if (Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)) return Path.GetFullPath(path);
            if (ToolLocator.IsMpvNet(path)) directory = Path.GetDirectoryName(Path.GetFullPath(path));
            else notice = UiCulture.Format(Messages.TheLibmpvPathMustPointToADLL, value);
        }
        else notice = UiCulture.Format(Messages.TheSpecifiedLibmpvDoesNotExist, value);
        if (directory == null) return null;
        string dll = Path.Combine(directory, FileName);
        if (File.Exists(dll)) return Path.GetFullPath(dll);
        notice = UiCulture.Format(Messages.CouldnTFindInTheSpecifiedFolder, FileName, directory);
        return null;
    }

    internal static Version CheckVersion(uint raw)
    {
        var version = new Version((int)(raw >> 16), (int)(raw & 0xffff));
        return version.Major == 2 ? version : throw new NotSupportedException(UiCulture.Format(Messages.LibmpvClientAPIVersionIsMajorVersionIs, version));
    }

    public static LibMpvInfo Probe(AppSettings settings) =>
        Probe(settings, PlayerLocations.SystemLocations, AppContext.BaseDirectory);

    private static (Version Api, string? Build) Inspect(string path)
    {
        if (MpvNativeApi.TryGetCached(path, out var cached))
            return (cached.Version, FileVersionInfo.GetVersionInfo(path).FileVersion);
        using var api = new MpvNativeApi(path);
        return (api.Version, FileVersionInfo.GetVersionInfo(path).FileVersion);
    }

    internal static LibMpvInfo Probe(AppSettings settings, PlayerLocations locations, string app,
        Func<string, (Version Api, string? Build)>? inspect = null)
    {
        string? configured = ConfiguredFile(settings.LibMpvPath, out var notice);
        LibMpvInfo Check(string path, string source)
        {
            try
            {
                var (api, build) = (inspect ?? Inspect)(path);
                string fallback = notice.Length == 0 ? "" : UiCulture.Format(Messages.UsingTheAutomaticallyDetectedDLL, notice, path);
                return new(path, api, UiCulture.Format(Messages.Libmpv2, fallback, build ?? $"API {api}", source, Path.GetDirectoryName(path)));
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
                or NotSupportedException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                return new(path, null, UiCulture.Format(Messages.CannotUseLibmpvSelectACompatibleDLLIn, notice, path, ex.Message));
            }
        }

        if (configured != null) return Check(configured, Messages.ConfiguredLocation);
        LibMpvInfo? firstError = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, source) in Directories(settings, locations, app))
        {
            var file = Path.Combine(dir, FileName);
            if (!File.Exists(file)) continue;
            var path = Path.GetFullPath(file);
            if (!seen.Add(path)) continue;
            var info = Check(path, source);
            if (info.Available) return info;
            firstError ??= info;
        }
        return firstError ?? new(null, null, UiCulture.Format(Messages.CouldnTFindInstallMpvNetOrSelect, notice, FileName));
    }
}
