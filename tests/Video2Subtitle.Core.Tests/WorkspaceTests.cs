using System.Net;
using System.Text.Json;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("v2s-workspace-");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string env = "V2S_TEST_" + Guid.NewGuid().ToString("N");
    private readonly string secret = Guid.NewGuid().ToString("N");

    [Fact]
    public async Task OverviewReadsFilmIntervalsLedgerAndStageStatesWithoutCreatingNewProjects()
    {
        var paths = new ProjectPaths(Path.Combine(temp.FullName, "fixture"));
        var empty = await ProjectOverview.ReadAsync(paths, null, true, Ct);
        Assert.Null(empty.Project);
        Assert.False(Directory.Exists(paths.DirectoryPath));
        var project = new Project { Id = "offline", VideoPath = "film.mp4", Media = new() { DurationMs = 1000 } };
        project.ResetStages();
        project.Stages[StageName.Segment] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        project.Stages[StageName.Analyze] = new(StageStatus.Failed, DateTimeOffset.UtcNow, Error: "分析失败");
        await AtomicJson.WriteAsync(paths.Manifest, project, V2sJsonContext.Default.Project, Ct);
        await AtomicJson.WriteAsync(paths.Vad, new(1000, 32, [0, 127, 255], [new(10, 160)]), SttJsonContext.Default.VadResult, Ct);
        await AtomicJson.WriteAsync(paths.Tokens, [new("分", 10, 50), new("开", 80, null), new("读", 120, 160)], V2sJsonContext.Default.TokenArray, Ct);
        await AtomicJson.WriteAsync(paths.Cues, [new() { Id = 1, Source = "甲", Translation = "一", StartMs = 10, EndMs = 50 },
            new() { Id = 2, Source = "乙", StartMs = 80, EndMs = 160 }], V2sJsonContext.Default.CueArray, Ct);
        await File.WriteAllTextAsync(paths.SttLog, """{"cost":0.02}""", Ct);
        await File.WriteAllTextAsync(paths.Llm, """{"cost":0.1,"correlationId":"other/run"}""", Ct);
        var result = await ProjectOverview.ReadAsync(paths, new([StageName.Segment], false), true, Ct);
        Assert.Equal(.12m, result.KnownCost);
        Assert.Equal(2, result.CueCount);
        Assert.Equal(new byte[] { 0, 127, 255 }, result.Density);
        Assert.Equal([new(10, 160)], result.Speech);
        Assert.Equal([new(10, 50), new(80, 160)], result.Transcribed);
        Assert.Equal([new(10, 50)], result.Translated);
        Assert.Equal(WorkspaceStageState.Stale, result.Stages[(int)StageName.Segment].State);
        Assert.Equal("分析失败", result.Stages[(int)StageName.Analyze].Error);
        Assert.NotNull(result.Stages[(int)StageName.Segment].Updated);
    }

    [Fact]
    public async Task RecentOrdersNewestEightAndLabelsMissingVideosAndWaitingJobs()
    {
        for (int i = 0; i < 10; i++)
        {
            var paths = new ProjectPaths(Path.Combine(temp.FullName, $"project{i}"));
            var p = new Project { Id = i.ToString(), VideoPath = Path.Combine(temp.FullName, $"video{i}.mp4") };
            p.ResetStages();
            if (i == 9) p.Stages[StageName.Translate] = new(StageStatus.Running, DateTimeOffset.UtcNow, "batch-write-offline");
            await AtomicJson.WriteAsync(paths.Manifest, p, V2sJsonContext.Default.Project, Ct);
            File.SetLastWriteTimeUtc(paths.Manifest, DateTime.UtcNow.AddDays(i - 10));
            if (i != 9) await File.WriteAllTextAsync(p.VideoPath, "", Ct);
        }
        var items = await ProjectOverview.RecentAsync(temp.FullName, true, Ct);
        Assert.Equal(8, items.Length);
        Assert.Equal("video9", items[0].Title);
        Assert.True(items[0].Missing);
        Assert.Contains("等待云端", items[0].Summary);
        Assert.False(items[1].Missing);
        Assert.Equal("video2", items[^1].Title);
    }

    [Fact]
    public async Task RecentUsesTheLaterOfManifestChangeAndLastOpen()
    {
        async Task<ProjectPaths> Create(string name, int daysAgo)
        {
            var paths = new ProjectPaths(Path.Combine(temp.FullName, name));
            var p = new Project { Id = name, VideoPath = Path.Combine(temp.FullName, name + ".mp4") };
            p.ResetStages();
            await AtomicJson.WriteAsync(paths.Manifest, p, V2sJsonContext.Default.Project, Ct);
            File.SetLastWriteTimeUtc(paths.Manifest, DateTime.UtcNow.AddDays(-daysAgo));
            return paths;
        }
        var opened = await Create("opened", 3);
        await Create("edited", 1);
        await ProjectOverview.MarkOpenedAsync(opened, Ct);
        var items = await ProjectOverview.RecentAsync(temp.FullName, true, Ct);
        Assert.Equal(["opened", "edited"], items.Select(i => i.Title));
        Assert.Equal(File.GetLastWriteTime(opened.LastOpened).ToString(Localization.Messages.RecentDateFormat,
            System.Globalization.CultureInfo.CurrentUICulture), items[0].When);

        // 早于清单修改的打开记录不改变顺序
        File.SetLastWriteTimeUtc(opened.LastOpened, DateTime.UtcNow.AddDays(-5));
        items = await ProjectOverview.RecentAsync(temp.FullName, true, Ct);
        Assert.Equal(["edited", "opened"], items.Select(i => i.Title));

        // 项目目录不存在时记录失败也不抛出
        await ProjectOverview.MarkOpenedAsync(new ProjectPaths(Path.Combine(temp.FullName, "missing")), Ct);
    }

    [Fact]
    public async Task ReferencesDpapiAndMetadataNeverReturnKeyMaterial()
    {
        var reference = new SecretRef("env:" + env);
        Assert.Contains("未设置", SettingsChecks.Key(reference));
        Environment.SetEnvironmentVariable(env, secret);
        Assert.Equal($"已从环境变量 {env} 读取。", SettingsChecks.Key(reference));
        Assert.DoesNotContain(secret, SettingsChecks.Key(new(secret)));
        Assert.Contains("无法解密", SettingsChecks.Key(new("dpapi:invalid")));
        SecretRef protectedKey;
        if (OperatingSystem.IsWindows())
        {
            protectedKey = SecretRef.Protect(secret);
            Assert.Contains("可以解密", SettingsChecks.Key(protectedKey));
        }
        else
        {
            // 其他系统没有 DPAPI：加密保存报不支持，密钥改从环境变量读。
            Assert.Throws<PlatformNotSupportedException>(() => SecretRef.Protect(secret));
            protectedKey = reference;
        }
        var store = new SettingsStore(Path.Combine(temp.FullName, "settings.json"));
        await store.SaveAsync(new() { OpenRouterKeyRef = protectedKey }, Ct);
        Assert.DoesNotContain(secret, await File.ReadAllTextAsync(store.FilePath, Ct));
        var s = await store.LoadAsync(Ct);
        Assert.Equal(secret, s.OpenRouterKeyRef.Resolve());
        Assert.DoesNotContain(secret, SettingsChecks.Redact($"密钥是 {secret}", s));
        string path = Path.Combine(temp.FullName, "account.json");
        var vertex = new VertexSettings { CredentialsPath = path };
        Assert.False((await SettingsChecks.AccountAsync(vertex, Ct)).Valid);
        await File.WriteAllTextAsync(path, """{"type":"other"}""", Ct);
        Assert.False((await SettingsChecks.AccountAsync(vertex, Ct)).Valid);
        await WriteAccount(path);
        var account = await SettingsChecks.AccountAsync(vertex, Ct);
        Assert.True(account.Valid);
        Assert.Equal(("offline", "test@example.invalid"), (account.ProjectId, account.Email));
        Assert.DoesNotContain(secret, account.ToString());
        Assert.Contains("可以写入", SettingsChecks.ProjectsDirectory(temp.FullName));
        Assert.Contains("无法写入", SettingsChecks.ProjectsDirectory(path));
        Assert.Contains("9.1", SettingsChecks.Tool(new Diagnostics.ToolStatus("ffmpeg", "tools/ffmpeg", "9.1", null)));
    }

    private Task WriteAccount(string path) => File.WriteAllTextAsync(path, $$"""
        {"type":"service_account","project_id":"offline","client_email":"test@example.invalid","private_key":"{{secret}}"}
        """, Ct);

    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(0)]
    public async Task ConnectionChecksOnlyQueryMetadataAndSuppressResponseAndExceptionBodies(int status)
    {
        string path = Path.Combine(temp.FullName, "sa.json");
        await WriteAccount(path);
        Environment.SetEnvironmentVariable(env, secret);
        var reference = new SecretRef("env:" + env);
        var settings = new AppSettings { OpenRouterKeyRef = reference, AiStudio = new() { ApiKey = reference },
            Vertex = new() { CredentialsPath = path } };
        var handler = new MetadataHandler(secret, status);
        using var http = new HttpClient(handler);
        var tester = new ConnectionTester(http) { GetAccess = (_, _) => status == 200 ?
            Task.FromResult(new VertexAccess("offline", secret)) : throw new HttpRequestException(secret) };
        var result = await tester.TestAsync(settings, Ct);
        Assert.Equal(2, handler.Paths.Count);
        Assert.Contains("https://openrouter.ai/api/v1/key", handler.Paths);
        Assert.Contains("https://generativelanguage.googleapis.com/v1beta/models", handler.Paths);
        Assert.True(handler.CorrectHeaders);
        Assert.DoesNotContain(secret, result.ToString());
        string expected = status switch { 200 => "成功", 0 => "网络", _ => status.ToString() };
        Assert.Contains(expected, result.OpenRouter);
        Assert.Contains(expected, result.AiStudio);
        Assert.Contains(status == 200 ? "已取得" : "失败", result.Vertex);
    }

    private sealed class MetadataHandler(string secret, int status) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public bool CorrectHeaders { get; private set; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsoluteUri);
            CorrectHeaders &= request.Method == HttpMethod.Get && request.Content == null &&
                (request.RequestUri.Host.StartsWith("openrouter") ? request.Headers.Authorization?.Parameter == secret :
                request.Headers.GetValues("x-goog-api-key").Single() == secret);
            if (status == 0) throw new HttpRequestException(secret);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(secret) });
        }
    }

    [Fact]
    public void ProgressMapsUnitsCloudWaitAndTerminalStates()
    {
        var p = new PipelineProgress(StageName.Transcribe, PipelineEvent.Progress, 3, 5, .24m, "转写");
        var display = WorkspaceProgress.Map(p)!;
        Assert.Equal(("3 / 5 块", .6, "$0.24"), (display.Detail, display.Progress, display.CostText));
        Assert.Equal("3 / 5 批", WorkspaceProgress.Map(p with { Stage = StageName.Translate })!.Detail);
        Assert.Contains("12 分钟", WorkspaceProgress.Map(p, TimeSpan.FromMinutes(12))!.Detail);
        Assert.Equal(WorkspaceStageState.Stopped, WorkspaceProgress.Map(p with { Event = PipelineEvent.Ended, Signal = PipelineSignal.Canceled, Message = "arbitrary" })!.State);
        Assert.Equal(WorkspaceStageState.Failed, WorkspaceProgress.Map(p with { Event = PipelineEvent.Ended, Signal = PipelineSignal.Failed, Message = "arbitrary" })!.State);
        Assert.True(double.IsNaN(WorkspaceProgress.Map(p with { Event = PipelineEvent.Started })!.Progress));
        Assert.Null(WorkspaceProgress.Map(p with { Event = PipelineEvent.Log, Message = "model usage" }));
    }

    [Fact]
    public void InvalidNumericFieldsExplainEachRejectedValue()
    {
        var invalid = new SettingsLimits(61, 4, double.NaN, 5, 2, 31, -1);
        Assert.All(new[] { invalid.SourceSoftLimitError, invalid.SourceHardLimitError, invalid.TranslationLimitError,
            invalid.MaxDurationSecError, invalid.CpsWarningError, invalid.MaxCostPerRunError }, e => Assert.NotEmpty(e));
        Assert.Empty(invalid.MinDurationSecError);
        Assert.NotEmpty((invalid with { SourceSoftLimit = 4.5 }).SourceSoftLimitError);
        Assert.Empty((invalid with { MaxCostPerRun = 0 }).MaxCostPerRunError);
    }

    [Fact]
    public async Task HostAllowsOnlyOneRunAndReleasesItAfterCancellation()
    {
        var host = new PipelineHost();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = host.RunAsync(async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }, Ct);
        await started.Task.WaitAsync(Ct);
        Assert.NotNull(host.Active);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAsync(_ => throw new NotSupportedException(), Ct));
        host.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Null(host.Active);
        var result = new PipelineResult(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus>(), 0, 0, TimeSpan.Zero, []);
        Assert.Same(result, await host.RunAsync(_ => Task.FromResult(result), Ct));
    }

    [Fact]
    public async Task DebounceAndCloseFlushPersistOnlyLatestSettings()
    {
        var store = new SettingsStore(Path.Combine(temp.FullName, "settings.json"));
        var service = new WorkspaceSettings(store, new());
        int notifications = 0;
        service.Changed += () => notifications++;
        service.Update(service.Current with { ThemeIndex = 1 });
        service.Update(service.Current with { ThemeIndex = 2, MaxCostPerRun = .5m });
        Assert.False(File.Exists(store.FilePath));
        await Task.Delay(750, Ct);
        Assert.Equal(.5m, (await store.LoadAsync(Ct)).MaxCostPerRun);
        service.Update(service.Current with { MpvDisableUpscale = false });
        await service.FlushAsync(Ct);
        var result = await store.LoadAsync(Ct);
        Assert.Equal(2, result.ThemeIndex);
        Assert.False(result.MpvDisableUpscale);
        Assert.Equal(3, notifications);
    }

    [Fact]
    public async Task FlushIncludesEditsMadeWhileWriting()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SettingsStore(Path.Combine(temp.FullName, "settings.json"));
        var service = new WorkspaceSettings(store, new()) { WriteSnapshot = async (s, ct) =>
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(ct);
            await store.SaveAsync(s, ct);
        } };
        service.Update(service.Current with { ThemeIndex = 1 });
        var flushing = service.FlushAsync(Ct);
        await entered.Task.WaitAsync(Ct);
        service.Update(service.Current with { ThemeIndex = 2 });
        resume.SetResult();
        await flushing;
        Assert.Equal(2, (await store.LoadAsync(Ct)).ThemeIndex);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidReferenceBlocksOnlyStagesUsingThatProvider(bool google)
    {
        var bad = new SecretRef("");
        var settings = google ? new AppSettings { AiStudio = new() { ApiKey = bad } } :
            new AppSettings { OpenRouterKeyRef = bad };
        var service = new WorkspaceSettings(null, settings);
        var options = new ProjectOptions();
        var stage = google ? StageName.Translate : StageName.Transcribe;
        var route = options.Translate with { Provider = google ? LlmProvider.AiStudio : LlmProvider.OpenRouter };
        Assert.NotEmpty(service.RunErrorFor(options with { Translate = route }, new([stage], false)));
        Assert.Empty(service.RunErrorFor(options, new([StageName.Translate], false)));
        Assert.Empty(service.RunErrorFor(options, new([StageName.Export], false)));
    }

    [Fact]
    public void RunChecksKeysForPlannedRequestsInsteadOfRecordedProviders()
    {
        Environment.SetEnvironmentVariable(env, Guid.NewGuid().ToString("N"));
        var settings = new AppSettings { OpenRouterKeyRef = SecretRef.Unconfigured,
            AiStudio = new() { ApiKey = new("env:" + env) } };
        var workspace = new WorkspaceSettings(null, settings);
        var original = new ProjectOptions { Translate = LlmRoute.OpenRouterAnalysis };
        var next = original with { Translate = new(LlmProvider.AiStudio, "fixture") };
        var reviewed = new RunPlan([StageName.Translate, StageName.Export], false) { PlannedOptions = next };
        Assert.Empty(workspace.RunErrorFor(original, reviewed));
        Assert.Equal(PipelineFailure.OpenRouterKey, workspace.CheckRun(next, reviewed with { PlannedOptions = original }).Failure);
        Assert.Empty(workspace.RunErrorFor(original, reviewed with { Stages = [StageName.Export], PlannedOptions = original }));
    }

    [Fact]
    public void MissingCompatibleBaseUrlShowsConfigurationPrompt()
    {
        var settings = new AppSettings { Translate = LlmRoute.Parse("openai:fixture") };
        var recorded = new ProjectOptions();
        var plan = new RunPlan([StageName.Translate], false)
        {
            PlannedOptions = recorded with { Translate = settings.Translate }
        };
        string expected = Localization.Messages.EnterTheBaseUrlForTheOpenAICompatibleEndpoint;
        Assert.Equal((expected, PipelineFailure.None), WorkspaceSettings.KeyErrorFor(settings, recorded, plan));
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() =>
            settings.OpenAiCompatible.CheckRoute(settings.Translate, false)).Message);
    }

    [Theory]
    [InlineData(0, "$0.00")]
    [InlineData(2.014647, "$2.01")]
    [InlineData(0.000204, "$0.0002")]
    [InlineData(0.01, "$0.01")]
    public void CostUsesDisplayPrecision(double amount, string expected)
    {
        Assert.Equal(expected, WorkspaceProgress.Cost((decimal)amount));
        Assert.Equal("本次 " + expected, WorkspaceProgress.RunCost((decimal)amount));
    }

    [Fact]
    public async Task ClearingEitherReferenceCannotResurrectStoredAccountAfterRestart()
    {
        Environment.SetEnvironmentVariable(env, secret);
        var previous = new SecretRef("env:" + env);
        var settings = new AppSettings { OpenRouterKeyRef = previous, AiStudio = new() { ApiKey = previous } };
        var store = new SettingsStore(Path.Combine(temp.FullName, "settings.json"));
        await store.SaveAsync(settings, Ct);
        var service = new WorkspaceSettings(store, settings);
        service.Update(settings with { OpenRouterKeyRef = SettingsChecks.KeyReference(""),
            AiStudio = settings.AiStudio with { ApiKey = SettingsChecks.KeyReference("invalid input") } });
        await service.FlushAsync(Ct);
        var disk = await store.LoadAsync(Ct);
        Assert.Null(disk.OpenRouterKeyRef.ResolveStored());
        Assert.Null(disk.AiStudio.ApiKey.ResolveStored());
        using var http = new HttpClient(new MetadataHandler(secret, 200));
        var result = await new ConnectionTester(http).TestAsync(disk with { Vertex = new() { CredentialsPath = Path.Combine(temp.FullName, "absent") } }, Ct);
        Assert.Equal(SettingsChecks.Key(disk.OpenRouterKeyRef), result.OpenRouter);
        Assert.Equal(SettingsChecks.Key(disk.AiStudio.ApiKey), result.AiStudio);
        Assert.DoesNotContain("invalid input", await File.ReadAllTextAsync(store.FilePath, Ct));
    }

    [Fact]
    public async Task ClosingFreezesEditsAndFailedSaveReopensWorkspace()
    {
        var store = new SettingsStore(Path.Combine(temp.FullName, "settings.json"));
        bool fail = true;
        var service = new WorkspaceSettings(store, new()) { WriteSnapshot = (s, ct) =>
            fail ? throw new IOException("测试写入失败") : store.SaveAsync(s, ct) };
        service.FlushRequested += () => service.SetClosing(true);
        service.Update(service.Current with { ThemeIndex = 1 });
        var error = await Assert.ThrowsAsync<IOException>(() => service.FlushAsync(Ct));
        Assert.Contains("写入失败", error.Message);
        Assert.False(service.IsClosing);
        service.Update(service.Current with { ThemeIndex = 2 });
        fail = false;
        await service.FlushAsync(Ct);
        service.Update(service.Current with { ThemeIndex = 0 });
        Assert.True(service.IsClosing);
        Assert.Equal(2, service.Current.ThemeIndex);
        Assert.Equal(2, (await store.LoadAsync(Ct)).ThemeIndex);
        var host = new PipelineHost(service);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAsync(_ => throw new NotSupportedException(), Ct));
    }

    [Fact]
    public async Task ClosingSeesInFlightWriteEvenWhenDraftReturnsToSavedValue()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SettingsStore(Path.Combine(temp.FullName, "settings.json"));
        var original = new AppSettings();
        var service = new WorkspaceSettings(store, original) { WriteSnapshot = async (s, ct) =>
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(ct);
            await store.SaveAsync(s, ct);
        } };
        service.Update(original with { ThemeIndex = 1 });  // 必须不同于默认值（跟随系统 = 2）
        var flush = service.FlushAsync(Ct);
        await entered.Task.WaitAsync(Ct);
        service.Update(original);
        bool pending = service.HasPendingSave;
        resume.SetResult();
        await flush;
        Assert.True(pending);
        Assert.Equal(original.ThemeIndex, (await store.LoadAsync(Ct)).ThemeIndex);
    }

    [Fact]
    public async Task SourceOnlyOverviewAndRecentSkipInapplicableStages()
    {
        StageName[] bilingualStages = StageApplicability.ApplicableStages(SubtitleLayout.TranslationAbove);
        StageName[] sourceOnlyNoProofread = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Export];
        StageName[] sourceOnlyWithProofread = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Analyze, StageName.Proofread, StageName.Export];

        // 1. 仅原文未校对已完成（未做分析、翻译）：关闭校对时 ReadAsync 无 plan 按清单过滤，RecentAsync 显示已完成；
        //    打开校对时（且 Translate 未完成）包含 Analyze 与 Proofread，RecentAsync 显示停在全片分析。
        var doneDir = new ProjectPaths(Path.Combine(temp.FullName, "source-only-done"));
        var doneVideo = Path.Combine(temp.FullName, "source-only-done.mp4");
        await File.WriteAllTextAsync(doneVideo, "", Ct);
        var doneProject = new Project { Id = "so-done", VideoPath = doneVideo, Options = new() { Layout = SubtitleLayout.SourceOnly } };
        doneProject.ResetStages();
        foreach (var stage in sourceOnlyNoProofread) doneProject.Stages[stage] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await AtomicJson.WriteAsync(doneDir.Manifest, doneProject, V2sJsonContext.Default.Project, Ct);
        await AtomicJson.WriteAsync(doneDir.Cues, [new() { Id = 1, Source = "甲", StartMs = 0, EndMs = 500 },
            new() { Id = 2, Source = "乙", StartMs = 600, EndMs = 1000 }], V2sJsonContext.Default.CueArray, Ct);

        var overviewNoPlan = await ProjectOverview.ReadAsync(doneDir, null, false, Ct);
        Assert.Equal(sourceOnlyNoProofread, overviewNoPlan.Stages.Select(s => s.Stage));
        var overviewWithProofread = await ProjectOverview.ReadAsync(doneDir, null, true, Ct);
        Assert.Equal(sourceOnlyWithProofread, overviewWithProofread.Stages.Select(s => s.Stage));

        // 2. 有 plan 时以 plan.Applicable 为准（例如切回双语预览）。
        var bilingualPlan = new RunPlan([StageName.Analyze, StageName.Translate, StageName.Export], false)
            { Applicable = bilingualStages };
        var overviewWithBilingualPlan = await ProjectOverview.ReadAsync(doneDir, bilingualPlan, true, Ct);
        Assert.Equal(bilingualStages, overviewWithBilingualPlan.Stages.Select(s => s.Stage));

        // 3. 仅原文停在导出：关闭校对时 RecentAsync 跳过分析和翻译，显示停在导出。
        var exportDir = new ProjectPaths(Path.Combine(temp.FullName, "source-only-export"));
        var exportVideo = Path.Combine(temp.FullName, "source-only-export.mp4");
        await File.WriteAllTextAsync(exportVideo, "", Ct);
        var exportProject = new Project { Id = "so-export", VideoPath = exportVideo, Options = new() { Layout = SubtitleLayout.SourceOnly } };
        exportProject.ResetStages();
        foreach (var stage in sourceOnlyNoProofread.Where(s => s != StageName.Export))
            exportProject.Stages[stage] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await AtomicJson.WriteAsync(exportDir.Manifest, exportProject, V2sJsonContext.Default.Project, Ct);

        // 4. 清单 Layout 为 null 时视为非仅原文：停在分析，无 plan 返回双语全部七个阶段（不含 Proofread）。
        var nullLayoutDir = new ProjectPaths(Path.Combine(temp.FullName, "null-layout"));
        var nullLayoutVideo = Path.Combine(temp.FullName, "null-layout.mp4");
        await File.WriteAllTextAsync(nullLayoutVideo, "", Ct);
        var nullLayoutProject = new Project { Id = "null-layout", VideoPath = nullLayoutVideo };
        nullLayoutProject.ResetStages();
        foreach (var stage in sourceOnlyNoProofread) nullLayoutProject.Stages[stage] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await AtomicJson.WriteAsync(nullLayoutDir.Manifest, nullLayoutProject, V2sJsonContext.Default.Project, Ct);
        var nullOverview = await ProjectOverview.ReadAsync(nullLayoutDir, null, true, Ct);
        Assert.Equal(bilingualStages, nullOverview.Stages.Select(s => s.Stage));

        var recentNoProofread = await ProjectOverview.RecentAsync(temp.FullName, false, Ct);
        Assert.Equal("已完成 · 2 条", recentNoProofread.Single(r => r.Title == "source-only-done").Summary);
        Assert.Equal("停在导出", recentNoProofread.Single(r => r.Title == "source-only-export").Summary);
        Assert.Equal("停在全片分析", recentNoProofread.Single(r => r.Title == "null-layout").Summary);

        var recentWithProofread = await ProjectOverview.RecentAsync(temp.FullName, true, Ct);
        Assert.Equal("停在全片分析", recentWithProofread.Single(r => r.Title == "source-only-done").Summary);
        Assert.Equal("停在全片分析", recentWithProofread.Single(r => r.Title == "source-only-export").Summary);

        // 5. 仅原文但 Translate 已完成时，即使开启校对也跳过 Analyze 与 Proofread。
        doneProject.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await AtomicJson.WriteAsync(doneDir.Manifest, doneProject, V2sJsonContext.Default.Project, Ct);
        var translatedOverview = await ProjectOverview.ReadAsync(doneDir, null, true, Ct);
        Assert.Equal(sourceOnlyNoProofread, translatedOverview.Stages.Select(s => s.Stage));

        // 6. 仅原文但有未收回批量任务时，ReadAsync 无 plan 仍保留 Translate（不含 Analyze、Proofread）。
        doneProject.Stages[StageName.Translate] = new(StageStatus.Running, DateTimeOffset.UtcNow, "batch-write-pending");
        await AtomicJson.WriteAsync(doneDir.Manifest, doneProject, V2sJsonContext.Default.Project, Ct);
        var pendingOverview = await ProjectOverview.ReadAsync(doneDir, null, true, Ct);
        Assert.Equal([StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Translate, StageName.Export],
            pendingOverview.Stages.Select(s => s.Stage));
    }

    [Fact]
    public void SourceOnlyKeyCheckIgnoresTranslationAndAnalysisProviders()
    {
        Environment.SetEnvironmentVariable(env, secret);
        StageName[] sourceOnly = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Export];

        var openAiSettings = new AppSettings
        {
            OpenRouterKeyRef = new("env:" + env),
            Split = LlmRoute.OpenRouterSplit,
            Analyze = LlmRoute.Parse("openai:fixture"),
            Translate = LlmRoute.Parse("openai:fixture"),
            OpenAiCompatible = new() // 无 BaseUrl 与密钥
        };
        var openAiPlan = new RunPlan(sourceOnly, false)
        {
            Applicable = sourceOnly,
            PlannedOptions = new() { Split = openAiSettings.Split, Analyze = openAiSettings.Analyze, Translate = openAiSettings.Translate }
        };
        Assert.Equal(("", PipelineFailure.None), WorkspaceSettings.KeyErrorFor(openAiSettings, new(), openAiPlan));
        Assert.NotEmpty(WorkspaceSettings.KeyErrorFor(openAiSettings, new(),
            new RunPlan(Enum.GetValues<StageName>(), false) { PlannedOptions = openAiPlan.PlannedOptions }).Message);

        var agySettings = new AppSettings
        {
            OpenRouterKeyRef = new("env:" + env),
            Split = LlmRoute.OpenRouterSplit,
            Analyze = LlmRoute.Parse("antigravity:gemini-4-hydrogen"),
            Translate = LlmRoute.Parse("antigravity:gemini-4-hydrogen"),
            Antigravity = new() { AgyPath = Path.Combine(temp.FullName, "missing-agy.exe") }
        };
        var agyPlan = new RunPlan(sourceOnly, false)
        {
            Applicable = sourceOnly,
            PlannedOptions = new() { Split = agySettings.Split, Analyze = agySettings.Analyze, Translate = agySettings.Translate }
        };
        Assert.Equal(("", PipelineFailure.None), WorkspaceSettings.KeyErrorFor(agySettings, new(), agyPlan));
        Assert.NotEmpty(WorkspaceSettings.KeyErrorFor(agySettings, new(),
            new RunPlan(Enum.GetValues<StageName>(), false) { PlannedOptions = agyPlan.PlannedOptions }).Message);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(env, null);
        temp.Delete(true);
    }
}
