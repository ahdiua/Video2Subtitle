using Microsoft.Win32;
using System.Security;

namespace Video2Subtitle.Core.Media;

internal interface IPlayerEnvironment
{
    string? LocalAppDataFolder { get; }
    string? Variable(string name);
    IEnumerable<string> RegistryValues(bool currentUser, string key, string? valueName);
}

internal sealed class PlayerEnvironment : IPlayerEnvironment
{
    public string? LocalAppDataFolder => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string? Variable(string name) => Environment.GetEnvironmentVariable(name);

    public IEnumerable<string> RegistryValues(bool currentUser, string key, string? valueName)
    {
        if (!OperatingSystem.IsWindows()) yield break;
        foreach (var view in Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : [RegistryView.Registry32])
        {
            string? value;
            try
            {
                using var root = RegistryKey.OpenBaseKey(currentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, view);
                using var entry = root.OpenSubKey(key, writable: false);
                value = entry?.GetValue(valueName) as string;
            }
            catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException) { continue; }
            if (!string.IsNullOrWhiteSpace(value)) yield return value.Trim().Trim('"');
        }
    }
}

internal sealed class PlayerLocations(IPlayerEnvironment environment)
{
    // WinGet 清单中的 Inno ProductCode 在 _is1 前有两个右花括号。
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9AA2B100-BEF3-44D0-B819-D8FC3C4D557D}}_is1";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\mpvnet.exe";
    internal static PlayerLocations SystemLocations { get; } = new(new PlayerEnvironment());

    internal string? LocalAppData => Root("LOCALAPPDATA");
    internal string? UserHome => OperatingSystem.IsWindows() ? Root("USERPROFILE") : Root("HOME");

    internal IEnumerable<string> PathDirectories => (environment.Variable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => dir.Trim('"')).Where(dir => dir.Length > 0);

    internal IEnumerable<string> UserInstallDirectories(string product)
    {
        var local = Root("LOCALAPPDATA");
        if (local != null) yield return Path.Combine(local, "Programs", product);
        // 测试副本可单独重定向设置目录，已安装的播放器仍可能在 Windows 用户目录中。
        if (environment.LocalAppDataFolder is { Length: > 0 } known && Path.IsPathFullyQualified(known) &&
            !known.Equals(local, StringComparison.OrdinalIgnoreCase)) yield return Path.Combine(known, "Programs", product);
    }

    internal IEnumerable<string> InstallerDirectories(string product)
    {
        foreach (var dir in UserInstallDirectories(product)) yield return dir;
        if (Root("ProgramFiles") is { } machine) yield return Path.Combine(machine, product);
    }

    internal IEnumerable<string> ScoopDirectories(string product)
    {
        foreach (string root in ScoopRoots().Distinct(StringComparer.OrdinalIgnoreCase))
            yield return Path.Combine(root, "apps", product, "current");
    }

    private IEnumerable<string> ScoopRoots()
    {
        if (Root("SCOOP") is { } user) yield return user;
        if (Root("USERPROFILE") is { } home) yield return Path.Combine(home, "scoop");
        if (Root("SCOOP_GLOBAL") is { } global) yield return global;
        if (Root("ProgramData") is { } data) yield return Path.Combine(data, "scoop");
        // 自定义 Scoop 根可能只把 shims 加入了 PATH。
        foreach (var dir in PathDirectories.Where(Path.IsPathFullyQualified))
        {
            string path = Path.TrimEndingDirectorySeparator(dir);
            if (Path.GetFileName(path).Equals("shims", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(path) is { } root)
                yield return root;
        }
    }

    private string? Root(string variable) =>
        environment.Variable(variable) is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : null;

    internal IEnumerable<string> MpvInstallDirectories()
    {
        foreach (var dir in InstallerDirectories("mpv")) yield return dir;
        foreach (var dir in ScoopDirectories("mpv")) yield return dir;
        foreach (var dir in UserInstallDirectories("mpv-AnimeJaNai")) yield return dir;
    }

    internal IEnumerable<(string Directory, string Source)> RegisteredMpvNet()
    {
        foreach (bool user in new[] { true, false })
        {
            string scope = user ? Messages.User : Messages.System;
            foreach (var dir in environment.RegistryValues(user, Uninstall, "InstallLocation"))
                if (Path.IsPathFullyQualified(dir)) yield return (dir, UiCulture.Format(Messages.MpvNetUninstallRecord, scope));
            foreach (var exe in environment.RegistryValues(user, AppPaths, null))
                if (Path.IsPathFullyQualified(exe) && ToolLocator.IsMpvNet(exe) && File.Exists(exe))
                    yield return (Path.GetDirectoryName(exe)!, UiCulture.Format(Messages.MpvNetAppPaths, scope));
        }
    }
}
