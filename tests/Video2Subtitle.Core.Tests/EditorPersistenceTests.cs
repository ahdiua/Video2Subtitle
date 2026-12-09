using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditorRetranslationChecksSeenFileBeforeCallingModel(bool external)
    {
        var cues = await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        var doc = await new EditorStore(store, settings).LoadAsync(project, Ct);
        var llm = new LlmSplitterTests.Fake(Answer);
        var host = new PipelineHost { CreateTranslation = (s, config) => new(s, config, llm) };
        if (external)
            await store.WriteCuesAsync(project, [CueEditing.Translation(cues[0] with { Source = "另一条原文" }, "另一实例的定稿"), cues[1]], Ct);
        byte[] before = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var run = host.RetranslateAsync(session, settings, [doc.Cues[0].Id], null, new ProgressLog(), doc.FileHash, Ct);
        if (external)
        {
            var ex = await Assert.ThrowsAsync<EditorConflictException>(() => run);
            Assert.Contains("字幕已在别处修改，请重新载入后再选择要重译的条目", ex.Message);
            Assert.Empty(llm.Requests);
            Assert.Equal(before, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        }
        else
        {
            Assert.Equal(1, (await run).Applied);
            Assert.Single(llm.Requests);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EditorRetriesManifestFailureWithNewTypingAndRejectsOtherWriters(bool external, bool moreTyping)
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        await new ProjectTranslation(store, settings, new LlmSplitterTests.Fake(Answer)).RunAsync(Video, ct: Ct);
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        var editor = new EditorStore(store, settings) { FinishManifestAsync = async (p, ct) =>
        {
            if (++writes == 1)
            {
                installed.SetResult();
                await fail.Task.WaitAsync(Ct);
                throw new IOException("模拟清单写入失败");
            }
            await store.SaveLockedAsync(p, ct);
        } };
        var doc = await editor.LoadAsync(project, Ct);
        byte[] original = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var draft = CueEditing.Replace(doc.Cues, CueEditing.Translation(doc.Cues[0], "第一次修改"));
        string hash = doc.FileHash;
        var autosave = new EditorAutosave(async ct => hash = await editor.SaveAsync(project, hash, draft, ct), TimeSpan.FromHours(1));
        autosave.Changed();
        var first = autosave.FlushAsync(Ct);
        await installed.Task.WaitAsync(Ct);
        if (moreTyping)
        {
            draft = CueEditing.Replace(draft, CueEditing.Source(draft[1], "等待期间又输入"));
            autosave.Changed();
        }
        fail.SetResult();
        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.True(autosave.Pending);
        Assert.False(autosave.Conflicted);
        Assert.NotNull((await AtomicJson.ReadAsync(Paths.Manifest, V2sJsonContext.Default.Project, Ct)).PendingEdit);
        if (external)
        {
            // 另一个实例持有相同的载入摘要，也不能认领当前实例的 PendingEdit。
            var other = new EditorStore(store, settings);
            await Assert.ThrowsAsync<EditorConflictException>(() => other.SaveAsync(project, doc.FileHash, draft, Ct));
            await File.WriteAllBytesAsync(Paths.Cues, original, Ct);
            await Assert.ThrowsAsync<EditorConflictException>(() => autosave.FlushAsync(Ct));
            Assert.Equal(original, await File.ReadAllBytesAsync(Paths.Cues, Ct));
            return;
        }
        var closing = new WorkspaceSettings(null, settings) { FlushEditor = autosave.FlushAsync };
        await closing.FlushAsync(Ct);
        Assert.False(autosave.Conflicted);
        Assert.False(autosave.Pending);
        Assert.Equal(draft, await store.ReadCuesAsync(project, Ct));
        var disk = await AtomicJson.ReadAsync(Paths.Manifest, V2sJsonContext.Default.Project, Ct);
        Assert.Null(disk.PendingEdit);
        string analysis = ProjectAnalysis.Inputs(disk.Options.TargetLanguage, draft, disk.Options.Analyze).Hash;
        Assert.True(ProjectAnalysis.InspectExisting(disk, Bible, ref analysis, out _));
        Assert.True(await ProjectTranslation.IsCompleteAsync(disk, Paths, draft, Bible, disk.Options.Translate, settings.Anime, false, Ct));
        Assert.Equal(StageStatus.Pending, disk.Stages[StageName.Export].Status);
        Assert.Equal(moreTyping ? 3 : 2, writes);
    }

    [Fact]
    public async Task RetranslationPlaceholderLeavesPartialTranslationForReview()
    {
        var cues = await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        var merged = CueEditing.Merge([CueEditing.Translation(cues[0], "已有译文"), cues[1]], new HashSet<int> { cues[0].Id });
        await store.WriteCuesAsync(project, merged, Ct);
        var llm = new LlmSplitterTests.Fake(_ => throw new LlmBlockedException("SAFETY"));
        var service = new ProjectTranslation(store, settings, llm);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RetranslateAsync(Video, [cues[0].Id], null, null, null, Ct));
        Assert.Contains("未取得完整译文", error.Message);
        var saved = Assert.Single(await store.ReadCuesAsync(project, Ct));
        Assert.Equal("已有译文", saved.Translation);
        Assert.True(ProjectTranslation.IsMissing(saved));
    }

    private sealed class LocalReply : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""
                {"choices":[{"finish_reason":"stop","message":{"content":"{\"items\":[{\"id\":1,\"zh\":\"完成\",\"src_fix\":null}]}"}}],
                "usage":{"prompt_tokens":100,"completion_tokens":20,"cost":0.0012}}
                """) });
    }

    [Fact]
    public async Task RetranslationCostsReachProjectLedgerThroughRouterWithOfflineTransport()
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        var route = new LlmRoute(LlmProvider.OpenRouter, "google/gemini-3.5-flash-lite");
        string env = "V2S_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, Guid.NewGuid().ToString("N"));
        try
        {
            var config = settings with { Translate = route, OpenRouterKeyRef = new("env:" + env) };
            using var http = new HttpClient(new LocalReply());
            var service = new ProjectTranslation(store, config, new LlmRouter(config, Paths, http));
            var result = await service.RetranslateAsync(Video, [1], null, null, null, Ct);
            Assert.Equal(.0012m, result.Cost);
            Assert.Equal(result.Cost, (await ProjectOverview.ReadAsync(Paths, null, true, Ct)).KnownCost);
            Assert.Contains("/retranslate/", await File.ReadAllTextAsync(Paths.Llm, Ct));
        }
        finally { Environment.SetEnvironmentVariable(env, null); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedEditorCommitAdoptsOnlyIfNewCuesReachedDisk(bool installed)
    {
        var cues = await WriteCues(1);
        var original = await Manifest();
        var pending = new StageState(StageStatus.Done, DateTimeOffset.UtcNow, "已采纳");
        var next = new[] { cues[0] with { Source = "新内容" } };
        byte[] bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(next, V2sJsonContext.Readable.CueArray);
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        original.PendingEdit = new(hash, pending, pending, [1], ProjectExport.CuesHash(next));
        await store.SaveAsync(original, Ct);
        if (installed) await File.WriteAllBytesAsync(Paths.Cues, bytes, Ct);
        var recovered = await Manifest();
        Assert.Null(recovered.PendingEdit);
        Assert.Equal(installed ? StageStatus.Done : StageStatus.Pending, recovered.Stages[StageName.Translate].Status);
        Assert.Equal(installed ? [1] : Array.Empty<int>(), recovered.EditorChangedIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditorExportUsesCurrentLayoutAndConfirmsExternallyChangedFile(bool confirm)
    {
        var cues = await WriteCues(1);
        var editor = new EditorStore(store, settings);
        var doc = await editor.LoadAsync(project, Ct);
        var draft = new EditorAutosave(async ct =>
        {
            await editor.SaveAsync(project, doc.FileHash, [CueEditing.Translation(cues[0], "最终字幕")], ct);
        });
        draft.Changed();
        await draft.FlushAsync(Ct);
        string hash = (await editor.LoadAsync(project, Ct)).FileHash;
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        var host = new PipelineHost();
        var options = new ExportOptions(SubtitleLayout.TranslationOnly, Format: SubtitleFormat.Srt);
        var first = await host.ExportEditorAsync(session, settings, options, hash, _ => throw new InvalidOperationException(), Ct);
        string path = Assert.Single(first.OutputFiles);
        string generated = await File.ReadAllTextAsync(path, Ct);
        Assert.Contains("最终字幕", generated);
        Assert.DoesNotContain(cues[0].Source, generated);
        await File.WriteAllTextAsync(path, "外部字幕", Ct);
        int confirmations = 0;
        var run = host.ExportEditorAsync(session, settings, options, hash, reason =>
        {
            Assert.NotNull(host.Active);
            Assert.Contains(path, reason);
            confirmations++;
            return Task.FromResult(confirm);
        }, Ct);
        if (confirm) await run;
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, confirmations);
        Assert.Equal(confirm ? generated : "外部字幕", await File.ReadAllTextAsync(path, Ct));
        Assert.False(File.Exists(Paths.Llm));
    }

    private sealed class ProgressLog : IProgress<PipelineProgress>
    {
        public List<PipelineProgress> Events { get; } = [];
        public void Report(PipelineProgress p) => Events.Add(p);
    }

    [Fact]
    public async Task LocalRetranslationUsesContiguousGroupsContextHintAndSettingsTier()
    {
        var cues = await WriteCues(45);
        var config = settings with { Translate = new(LlmProvider.AiStudio, "fixture", ServiceTier: ServiceTier.Flex) };
        foreach (var cue in cues) { cue.Translation = $"旧{cue.Id}"; cue.Flags = CueFlags.Edited; }
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        var fake = new LlmSplitterTests.Fake(Answer);
        await new ProjectTranslation(store, settings, fake).RunAsync(Video, ct: Ct);
        var previous = await Manifest();
        var log = new ProgressLog();
        int[] ids = [.. Enumerable.Range(8, 26), 40];
        var result = await new ProjectTranslation(store, config, fake).RetranslateAsync(Video, ids, "更口语一点", null, log, Ct);
        Assert.Equal(27, result.Applied);
        Assert.Equal(3, fake.Requests.Count);
        Assert.All(fake.Requests, r =>
        {
            Assert.Equal(config.Translate, r.Route);
            Assert.Contains(Bible.Tone, r.System);
            Assert.Equal("用户对现有译文不满意，要求：更口语一点。请按要求给出新的译法。", Input(r).Feedback);
            Assert.Contains("current", r.System);
            Assert.All(Input(r).Items, item => Assert.Equal($"旧{item.Id}", item.Current));
        });
        Assert.Equal(ids, fake.Requests.SelectMany(r => Input(r).Items).Select(i => i.Id));
        var first = Input(fake.Requests[0]);
        Assert.Equal(Enumerable.Range(2, 6), first.Previous.Select(c => c.Id));
        Assert.Equal(Enumerable.Range(2, 6).Select(i => $"旧{i}"), first.Previous.Select(c => c.Zh));
        Assert.Equal(Enumerable.Range(33, 4), first.Following.Select(c => c.Id));
        Assert.Equal("译文32", Input(fake.Requests[1]).Previous[^1].Zh);
        Assert.All(result.Cues, c => Assert.Equal(!ids.Contains(c.Id), c.Flags.HasFlag(CueFlags.Edited)));
        Assert.All(log.Events, p => Assert.Equal(StageName.Translate, p.Stage));
        Assert.Contains("Flex", log.Events[0].Message);
        Assert.Equal((27, 27), (log.Events[^1].Completed, log.Events[^1].Total));
        var current = await Manifest();
        Assert.Equal(previous.Options.Translate, current.Options.Translate);
        Assert.Equal(StageStatus.Done, current.Stages[StageName.Translate].Status);
    }

    [Fact]
    public async Task LocalRetranslationPreservesConcurrentEditAndChargesOnlyAllowedBatches()
    {
        var cues = await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var editor = new EditorStore(store, settings);
        var fake = new EditingClient(async ct =>
        {
            var opened = await editor.LoadAsync(project, ct);
            await editor.SaveAsync(project, opened.FileHash, CueEditing.Replace(cues, CueEditing.Translation(cues[0], "用户后改")), ct);
        });
        var result = await new ProjectTranslation(store, settings, fake).RetranslateAsync(Video, [1, 2], null, null, null, Ct);
        Assert.Equal(1, result.Applied);
        Assert.Equal("用户后改", result.Cues[0].Translation);
        Assert.Equal("译文2", result.Cues[1].Translation);
        int charged = 0;
        var limited = new ScriptedClient(async (r, ct) =>
        {
            await r.Budget!.ReserveAsync(.01m, ct);
            r.Budget.Settle(.01m, .01m);
            charged++;
            return Answer(r);
        });
        var service = new ProjectTranslation(store, settings with { MaxCostPerRun = .01m }, limited);
        await Assert.ThrowsAsync<LlmBudgetException>(() => service.RetranslateAsync(Video, [1, 4], null, null, null, Ct));
        Assert.Equal(1, charged);
        Assert.Equal("译文1", (await store.ReadCuesAsync(project, Ct))[0].Translation);
        Assert.Null((await store.ReadCuesAsync(project, Ct))[3].Translation);
    }

    [Fact]
    public async Task LocalCancellationLeavesUnfinishedHumanTranslationIntactAndReleasesRunLock()
    {
        var cues = await WriteCues(1);
        cues[0] = CueEditing.Translation(cues[0], "人工定稿");
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new ScriptedClient(async (_, ct) => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); return ""; });
        var host = new PipelineHost { CreateTranslation = (s, config) => new(s, config, fake) };
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        List<bool> busy = [];
        host.RunningChanged += busy.Add;
        var hash = await EditorStore.FileHashAsync(Paths.Cues, Ct);
        var run = host.RetranslateAsync(session, settings, [1], null, new ProgressLog(), hash, Ct);
        await started.Task.WaitAsync(Ct);
        Assert.NotNull(host.Active);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAsync(_ => throw new InvalidOperationException("不能进入"), Ct));
        Assert.Throws<IOException>(() => ProjectStore.Lock(Paths, ".pipeline.lock"));
        using (ProjectStore.Lock(Paths)) { }
        host.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal([true, false], busy);
        Assert.Null(host.Active);
        Assert.Equal(cues, await store.ReadCuesAsync(project, Ct));
        using var unlocked = ProjectStore.Lock(Paths, ".pipeline.lock");
    }

    [Fact]
    public async Task EditorSaveDetectsExternalBytesAndKeepsSelectionOnOwnRefresh()
    {
        var cues = await WriteCues(2);
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        var editor = new EditorStore(store, settings);
        var opened = await editor.LoadAsync(project, Ct);
        var buffer = new EditorBuffer(cues);
        buffer.Select([2]);
        int changes = 0;
        session.Changed += () => changes++;
        buffer.Edit(CueEditing.Replace(cues, CueEditing.Translation(cues[1], "人工")), [2]);
        var hash = await editor.SaveAsync(project, opened.FileHash, buffer.Cues, Ct);
        Assert.Equal(0, changes);
        Assert.Equal([2], buffer.Selection);
        await File.AppendAllTextAsync(Paths.Cues, " ", Ct);
        byte[] external = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        await Assert.ThrowsAsync<EditorConflictException>(() => editor.SaveAsync(project, hash, cues, Ct));
        Assert.Equal(external, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        var refreshed = await editor.LoadAsync(project, Ct);
        Assert.NotEqual(hash, refreshed.FileHash);
        Assert.Equal("人工", refreshed.Cues[1].Translation);
        session.FlushEditor = _ => throw new EditorConflictException();
        await Assert.ThrowsAsync<EditorConflictException>(() => session.OpenAsync(Video + ".next", settings, Ct));
        Assert.Equal(Video, session.Video);
        Assert.False(session.IsOpening);
    }

    [Fact]
    public async Task FailedTranslationStaysFailedAndOnlyMatchingBatchesCanBeReusedAfterEdit()
    {
        await WriteCues(104);
        await store.WriteBibleAsync(project, Bible, Ct);
        var broken = new LlmSplitterTests.Fake(r => Input(r).Items[0].Id == 1 ? throw new IOException("离线中断") : Answer(r));
        await Assert.ThrowsAsync<TranslationIncompleteException>(() => new ProjectTranslation(store, settings, broken).RunAsync(Video, ct: Ct));
        var editor = new EditorStore(store, settings);
        var doc = await editor.LoadAsync(project, Ct);
        await editor.SaveAsync(project, doc.FileHash, CueEditing.Replace(doc.Cues, CueEditing.Source(doc.Cues[0], "修正")), Ct);
        Assert.Equal(StageStatus.Failed, (await Manifest()).Stages[StageName.Translate].Status);
        var resumed = new LlmSplitterTests.Fake(Answer);
        var result = await new ProjectTranslation(store, settings, resumed).RunAsync(Video, ct: Ct);
        Assert.Equal(6, result.Batches.Count(b => b.Cached));
        Assert.Equal([1, 26], resumed.Requests.Select(r => Input(r).Items[0].Id));
    }

    [Theory]
    [InlineData("bible")]
    [InlineData("route")]
    [InlineData("language")]
    [InlineData("limit")]
    public async Task SaveCannotAdoptPreviouslyStaleGlobalInputs(string change)
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var llm = new LlmSplitterTests.Fake(Answer);
        await new ProjectTranslation(store, settings, llm).RunAsync(Video, ct: Ct);
        var completed = await Manifest();
        var config = settings;
        var doc = await new EditorStore(store, settings).LoadAsync(completed, Ct);
        switch (change)
        {
            case "bible": await store.WriteBibleAsync(completed, Bible with { Tone = "严肃" }, Ct); break;
            case "limit": config = settings with { Anime = settings.Anime with { TranslationLimit = 15 } }; break;
            case "route": completed.Options = completed.Options with { Translate = completed.Options.Translate with { Model = "另一模型" } }; break;
            case "language": completed.Options = completed.Options with { TargetLanguage = "en" }; break;
        }
        await store.SaveAsync(completed, Ct);
        await new EditorStore(store, config).SaveAsync(completed, doc.FileHash,
            CueEditing.Replace(doc.Cues, CueEditing.Source(doc.Cues[0], "原文修正")), Ct);
        var disk = await Manifest();
        Assert.Equal(completed.Stages[StageName.Translate], disk.Stages[StageName.Translate]);
        Assert.False(await ProjectTranslation.MatchesInputsAsync(disk, Paths, await store.ReadCuesAsync(disk, Ct),
            await store.ReadBibleAsync(disk, Ct), disk.Options.Translate, config.Anime, true, Ct));
    }

    [Fact]
    public async Task UnverifiableLegacyReceiptDoesNotBlockSavingOrAuthorizeAdoption()
    {
        var cues = await WriteCues(1);
        await store.WriteBibleAsync(project, Bible, Ct);
        var receipt = new StageState(StageStatus.Done, DateTimeOffset.UtcNow, "batch-write-unverified");
        project.Stages[StageName.Translate] = receipt;
        await store.SaveAsync(project, Ct);
        var editor = new EditorStore(store, settings);
        var opened = await editor.LoadAsync(project, Ct);
        await editor.SaveAsync(project, opened.FileHash, [CueEditing.Translation(cues[0], "校对结果")], Ct);
        Assert.Equal(receipt, (await Manifest()).Stages[StageName.Translate]);
        Assert.Equal("校对结果", (await store.ReadCuesAsync(project, Ct))[0].Translation);
    }
}
