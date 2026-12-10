using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Players;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

internal sealed class TestPlayerEnvironment : IPlayerEnvironment
{
    public string? LocalAppDataFolder { get; set; }
    internal Dictionary<string, string?> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<(bool User, string Key, string? Value), string[]> Registry { get; } = new();
    public string? Variable(string name) => Variables.GetValueOrDefault(name);
    public IEnumerable<string> RegistryValues(bool user, string key, string? valueName) =>
        Registry.GetValueOrDefault((user, key, valueName)) ?? [];
}

public sealed class PlayerDiscoveryTests : IDisposable
{
    private const string ArpKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9AA2B100-BEF3-44D0-B819-D8FC3C4D557D}}_is1";
    private const string AppKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\mpvnet.exe";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("v2s-discovery-");
    private readonly TestPlayerEnvironment env = new();
    public void Dispose() => root.Delete(true);

    private string Dir(string path) => Path.GetFullPath(Path.Combine(root.FullName, path));
    private string Touch(string dir, string name)
    {
        string path = Path.Combine(Dir(dir), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return path;
    }
    private LibMpvInfo Probe(AppSettings settings, Func<string, (Version, string?)>? inspect = null) =>
        LibMpv.Probe(settings, new PlayerLocations(env), Dir("app"), inspect ?? (_ => (new Version(2, 6), "v0.42")));

    [Theory]
    [InlineData("dll")]
    [InlineData("directory")]
    [InlineData("exe")]
    public void AllExplicitFormsPreferAdjacentLibrary(string form)
    {
        string dll = Touch("配置 with spaces", LibMpv.FileName);
        string exe = Touch("配置 with spaces", "mpvnet.exe");
        Touch("app", LibMpv.FileName);
        string configured = form switch { "dll" => dll, "exe" => exe, _ => Path.GetDirectoryName(exe)! };
        var info = Probe(new() { LibMpvPath = configured });
        Assert.Equal(dll, info.Path);
        Assert.True(info.Available);
        Assert.Contains("设置指定", info.Message);
        Assert.DoesNotContain("不存在", info.Message);
    }

    [Fact]
    public void DiscoveryUsesRegisteredPackageAndPortableLocationsInOrder()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("内嵌播放只用于 Windows App");
        env.Variables["LOCALAPPDATA"] = Dir("local");
        env.Variables["ProgramFiles"] = Dir("programs");
        env.Variables["SCOOP"] = Dir("custom");
        env.Variables["SCOOP_GLOBAL"] = Dir("global");
        env.Variables["USERPROFILE"] = Dir("user");
        env.Variables["ProgramData"] = Dir("data");
        env.Variables["PATH"] = string.Join(Path.PathSeparator, Dir("bare"), Dir("onpath"), Dir("mpv"), Dir("other/shims"));
        env.Registry[(true, ArpKey, "InstallLocation")] = [Dir("removed"), Dir("user-uninstall")];
        env.Registry[(false, ArpKey, "InstallLocation")] = [Dir("machine-uninstall")];
        env.Registry[(true, AppKey, null)] = [Touch("user-app", "mpvnet.exe")];
        env.Registry[(false, AppKey, null)] = [Touch("machine-app", "mpvnet.exe")];
        Touch("onpath", "mpvnet.exe");
        Touch("mpv", "mpv.exe");
        var settings = new AppSettings { MpvPath = Touch("configured-exe", "mpvnet.exe") };
        (string Dir, string Source)[] expected = [
            ("configured-exe", "设置的外部播放器"), ("user-uninstall", "用户卸载信息"), ("user-app", "用户 App Paths"),
            ("machine-uninstall", "系统卸载信息"), ("machine-app", "系统 App Paths"), ("onpath", "mpv.net（PATH）"),
            ("local/Programs/mpv.net", "mpv.net 安装目录"), ("programs/mpv.net", "mpv.net 安装目录"),
            ("custom/apps/mpv.net/current", "Scoop"), ("user/scoop/apps/mpv.net/current", "Scoop"),
            ("global/apps/mpv.net/current", "Scoop"), ("data/scoop/apps/mpv.net/current", "Scoop"),
            ("other/apps/mpv.net/current", "Scoop"), ("local/Programs/mpv-AnimeJaNai", "AnimeJaNai"),
            ("mpv", "mpv 可执行文件目录"), ("app", "应用目录"), ("bare", "PATH")
        ];
        foreach (var item in expected) Touch(item.Dir, LibMpv.FileName);
        foreach (var item in expected)
        {
            var info = Probe(settings);
            Assert.Equal(Path.Combine(Dir(item.Dir), LibMpv.FileName), info.Path);
            Assert.Contains(item.Source, info.Message);
            Assert.Contains(Dir(item.Dir), info.Message);
            File.Delete(info.Path!);
        }
        Assert.Contains("找不到 libmpv-2.dll", Probe(settings).Message);
    }

    [Theory]
    [InlineData("missing.dll", "不存在")]
    [InlineData("folder", "目录中找不到")]
    [InlineData("folder/mpvnet.exe", "目录中找不到")]
    [InlineData("other.exe", "应为 DLL")]
    public void BadConfiguredLocationReportsFallback(string path, string reason)
    {
        Touch("folder", "mpvnet.exe");
        Touch(".", "other.exe");
        var found = Touch("app", LibMpv.FileName);
        var info = Probe(new() { LibMpvPath = Dir(path) });
        Assert.Equal(found, info.Path);
        Assert.Contains(reason, info.Message);
        Assert.Contains("已改用自动找到的", info.Message);
        Assert.Contains(found, info.Message);
        File.Delete(found);
        var missing = Probe(new() { LibMpvPath = Dir(path) });
        Assert.Contains(reason, missing.Message);
        Assert.False(missing.Available);
    }

    [Fact]
    public void IncompatibleAutoCandidateFallsThroughButExplicitLibraryReportsError()
    {
        env.Registry[(true, ArpKey, "InstallLocation")] = [Dir("old")];
        string bad = Touch("old", LibMpv.FileName), valid = Touch("app", LibMpv.FileName);
        (Version, string?) Inspect(string path) => path == bad ? throw new BadImageFormatException("错误架构") : (new(2, 6), null);
        Assert.Equal(valid, Probe(new(), Inspect).Path);
        var explicitError = Probe(new() { LibMpvPath = bad }, Inspect);
        Assert.False(explicitError.Available);
        Assert.Contains("错误架构", explicitError.Message);
    }

    [Fact]
    public void StandaloneMpvOnPathDoesNotHideCompatibleScoopLibrary()
    {
        env.Variables["PATH"] = Dir("standalone");
        env.Variables["SCOOP"] = Dir("scoop");
        string first = Touch("standalone", OperatingSystem.IsWindows() ? "mpv.exe" : "mpv");
        Touch("scoop/apps/mpv/current", "mpv.exe");
        string dll = Touch("scoop/apps/mpv/current", LibMpv.FileName);

        Assert.Equal(first, new ToolLocator(new(), new PlayerLocations(env)).Find("mpv"));
        var library = Probe(new());
        Assert.True(library.Available, library.Message);
        Assert.Equal(dll, library.Path);
        Assert.Contains("mpv 可执行文件目录", library.Message);
    }

    [Fact]
    public void IsolatedLocalAppDataStillFindsTheInstalledUserBundle()
    {
        env.Variables["LOCALAPPDATA"] = Dir("isolated");
        env.LocalAppDataFolder = Dir("windows-user");
        string bundle = "windows-user/Programs/mpv-AnimeJaNai";
        string exe = Touch(bundle, "mpv.exe"), dll = Touch(bundle, LibMpv.FileName);
        Assert.Equal(exe, new ToolLocator(new(), new PlayerLocations(env)).Find("mpv"));
        Assert.Equal(dll, Probe(new()).Path);
    }

    [Fact]
    public void MpvAutoCandidatesRequireAnExistingExecutableAndRespectPathFirst()
    {
        env.Variables["PATH"] = Dir("path");
        env.Variables["LOCALAPPDATA"] = Dir("local");
        env.Variables["ProgramFiles"] = Dir("programs");
        env.Variables["USERPROFILE"] = Dir("user");
        env.Variables["ProgramData"] = Dir("data");
        var locator = new ToolLocator(new(), new PlayerLocations(env));
        string[] dirs = ["path", "local/Programs/mpv", "programs/mpv", "user/scoop/apps/mpv/current",
            "data/scoop/apps/mpv/current", "local/Programs/mpv-AnimeJaNai"];
        string onPath = OperatingSystem.IsWindows() ? "mpv.exe" : "mpv";
        var files = dirs.Select((dir, i) => Touch(dir, i == 0 ? onPath : "mpv.exe")).ToArray();
        Touch("path", "mpvnet.exe");
        foreach (var file in files)
        {
            Assert.Equal(file, locator.Find("mpv"));
            File.Delete(file);
        }
        Assert.Null(locator.Find("mpv"));
    }
}
