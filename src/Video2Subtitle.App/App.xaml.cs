using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using System.Globalization;
using Video2Subtitle.App.Services;
using Video2Subtitle.App.ViewModels;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App;

public partial class App : Application
{
    private static ServiceProvider services = null!;
    internal static MainWindow Window { get; private set; } = null!;
    internal static T Get<T>() where T : notnull => services.GetRequiredService<T>();
    private WorkspaceSettings? settings;
    private readonly object logLock = new();

    public App()
    {
        UnhandledException += (_, e) => { e.Handled = true; Report(e.Exception); };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) Report(ex); };
        TaskScheduler.UnobservedTaskException += (_, e) => { e.SetObserved(); Report(e.Exception); };
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        bool demo = Environment.GetEnvironmentVariable("V2S_DEMO") is "sample" or "empty" or "batch";
        SettingsStore? store = demo ? null : new();
        Exception? loadError = null;
        AppSettings initial = new();
        if (store != null)
        {
            try { initial = await store.LoadAsync(CancellationToken.None); }
            catch (Exception ex) { loadError = ex; store = null; initial = initial with { Proxy = ProxySettings.Invalid }; }
        }
        string language = Core.Localization.UiCulture.Resolve(initial.InterfaceLanguage, CultureInfo.CurrentUICulture.Name,
            Environment.GetEnvironmentVariable("V2S_LANG"));
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language;
        Core.Localization.UiCulture.Set(language);
        var proxy = NetworkProxy.Install(initial.Proxy);
        settings = new(store, initial);
        settings.Changed += () => proxy.Update(settings.Current.Proxy);
        settings.SaveFailed += Report;
        services = new ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton<ProjectSession>()
            .AddSingleton<PipelineHost>()
            .AddSingleton<PageNavigation>()
            .AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) })
            .AddSingleton<ConnectionTester>()
            .AddSingleton(sp =>
            {
                var editor = demo ? SampleData.Editor() : new EditorViewModel(settings, sp.GetRequiredService<ProjectSession>(),
                    sp.GetRequiredService<PipelineHost>(), sp.GetRequiredService<ProjectViewModel>());
                editor.Navigation = sp.GetRequiredService<PageNavigation>();
                return editor;
            })
            .AddSingleton(sp =>
            {
                var bible = demo ? SampleData.Bible() : new BibleViewModel(sp.GetRequiredService<ProjectSession>(), settings,
                    sp.GetRequiredService<PipelineHost>(), sp.GetRequiredService<ProjectViewModel>());
                bible.Navigation = sp.GetRequiredService<PageNavigation>();
                return bible;
            })
            .AddSingleton(sp => demo ? SampleData.Project() :
                new ProjectViewModel(settings, sp.GetRequiredService<ProjectSession>(), sp.GetRequiredService<PipelineHost>()))
            .AddSingleton(sp =>
            {
                if (!demo) return new SettingsViewModel(settings, sp.GetRequiredService<ConnectionTester>(), proxy);
                var sample = SampleData.Settings();
                sample.ThemeIndex = Environment.GetEnvironmentVariable("V2S_THEME") == "Light" ? 1 : 0;
                return sample;
            })
            .BuildServiceProvider();
        Window = new MainWindow();
        Window.Activate();
        var editor = Get<EditorViewModel>();
        var bible = Get<BibleViewModel>();
        if (!demo)
        {
            var session = Get<ProjectSession>();
            session.BeforeSwitch = editor.ClosePlayerAsync;
            session.FlushEditor = settings.FlushEditor = async ct => { await editor.FlushAsync(ct); await bible.FlushAsync(ct); };
        }
        if (loadError != null) Report(new InvalidDataException(AppText.Get("CouldnTReadSettingsJsonTemporarySettingsAre"), loadError));
        await Task.WhenAll(Get<ProjectViewModel>().InitializeAsync(), Get<SettingsViewModel>().InitializeAsync());
        // 开发期：V2S_OPEN 指定启动后直接打开的视频，便于截图自查
        if (!demo && Environment.GetEnvironmentVariable("V2S_OPEN") is { Length: > 0 } open)
            await Get<ProjectViewModel>().OpenVideoCommand.ExecuteAsync(open);
    }

    private void Report(Exception error)
    {
        string reason = SettingsChecks.Redact(error.Message, settings?.Current ?? new());
        string path = Path.Combine(SettingsStore.AppDirectory, "logs", $"app-{DateTime.Now:yyyy-MM-dd}.log");
        try
        {
            lock (logLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {error.GetType().Name} {reason.ReplaceLineEndings(" ")}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { path = AppText.Format("WriteFailed", path); }
        Window?.DispatcherQueue.TryEnqueue(async () =>
        {
            try { await DesktopDialogs.ShowAsync(AppText.Get("ApplicationError"), AppText.Format("ErrorLogLocation", reason, path)); }
            catch (Exception) { /* 窗口关闭时无法再显示对话框，诊断已落盘。 */ }
        });
    }
}
