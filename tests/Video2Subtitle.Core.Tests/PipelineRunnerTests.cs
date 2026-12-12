using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class PipelineRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly StageName[] Stages = StageApplicability.ApplicableStages(SubtitleLayout.TranslationAbove);

    [Fact]
    public async Task FailedOptionalAnnotationsStillExport()
    {
        var fake = new FakeStages { During = stage =>
        {
            if (stage == StageName.Annotate) throw new LlmFormatException("");
        }};
        var result = await fake.Runner.RunAsync("sample.mkv", new() { Annotations = AnnotationMode.Selected }, fake, Ct);
        Assert.Equal(PipelineOutcome.Completed, result.Outcome);
        Assert.Equal(StageStatus.Failed, result.Stages[StageName.Annotate]);
        Assert.Equal(StageStatus.Done, result.Stages[StageName.Export]);
        Assert.Equal([StageName.Translate, StageName.Annotate, StageName.Export], fake.Work.TakeLast(3));
        Assert.DoesNotContain(StageName.Annotate, Stages);
        Assert.DoesNotContain(StageName.Annotate, StageApplicability.ApplicableStages(SubtitleLayout.SourceOnly,
            annotations: AnnotationMode.Detailed));
    }

    private sealed class FakeStages : IProgress<PipelineProgress>, IPipelineStages
    {
        internal readonly List<StageName> Work = [];
        internal readonly List<PipelineProgress> Events = [];
        internal readonly Dictionary<StageName, string> Saved = [];
        internal readonly HashSet<LlmCostBudget> Budgets = [];
        internal Action<StageName>? During;
        internal bool Charge, CloudSubmitted;
        internal int Submitted;

        private StageName? checkpoint;
        private PipelineOptions? savedOptions;
        internal AppSettings Settings { get; init; } = new();
        internal PipelineRunner Runner => new(Settings, this);
        public void Report(PipelineProgress value) => Events.Add(value);
        public IDisposable? LockRun(string video) => null;

        public Task<StageName[]> ApplicableStagesAsync(PipelineRun run, CancellationToken ct) =>
            Task.FromResult(StageApplicability.ApplicableStages(
                StageApplicability.EffectiveLayout(null, Settings, run.Options.Export),
                CloudSubmitted,
                StageApplicability.EffectiveProofread(Settings, run.Options),
                Saved.ContainsKey(StageName.Translate), run.Options.Annotations));

        public Task<StageName?> PrepareAsync(PipelineRun run, CancellationToken ct) =>
            Task.FromResult(savedOptions == run.Options ? checkpoint : run.Options.FromStage);

        public Task SaveCheckpointAsync(PipelineRun run, StageName? nextStage, bool starting, CancellationToken ct)
        {
            checkpoint = nextStage;
            savedOptions = nextStage.HasValue ? run.Options : null;
            return Task.CompletedTask;
        }

        public async Task<StageOutcome> ExecuteAsync(StageName stage, PipelineRun run, bool force,
            StageReporter report, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string hash = stage >= StageName.Analyze ? run.Options.TargetLanguage ?? "zh" : "source";
            if (!force && Saved.GetValueOrDefault(stage) == hash)
                return new(true, Files: stage == StageName.Export ? ["短片.ass"] : null);
            Work.Add(stage);
            During?.Invoke(stage);
            ct.ThrowIfCancellationRequested();
            if (Charge && stage is StageName.Segment or StageName.Analyze or StageName.Translate or StageName.Proofread)
            {
                Budgets.Add(run.Budget);
                await run.Budget.ReserveAsync(.2m, ct);
                run.Budget.Settle(.2m, .2m);
            }
            if (run.Mode == TranslationMode.Batch && run.Options.NoWait && stage == StageName.Translate && !CloudSubmitted)
            {
                CloudSubmitted = true;
                Submitted++;
                return new(Waiting: true);
            }
            if (stage == StageName.Translate) CloudSubmitted = false;
            decimal stt = Charge && stage == StageName.Transcribe ? .03m : 0;
            report(1, 2, "第一部分", stt);
            report(2, 2, "第二部分", stt);
            Saved[stage] = hash;
            return new(OtherCost: stt, Files: stage == StageName.Export ? ["短片.ass"] : null);
        }
    }

    [Fact]
    public async Task CompletedStagesUseHashesAndFromStageForcesOnlySuffix()
    {
        var fake = new FakeStages();
        var first = await fake.Runner.RunAsync("短片.mkv", new(), fake, Ct);
        Assert.Equal(Stages, fake.Work);
        Assert.Equal(Stages, fake.Events.Where(e => e.Event == PipelineEvent.Started).Select(e => e.Stage));
        Assert.Equal(Stages, fake.Events.Where(e => e.Event == PipelineEvent.Ended).Select(e => e.Stage));
        Assert.Equal(["短片.ass"], first.OutputFiles);
        Assert.All(first.Stages.Values, s => Assert.Equal(StageStatus.Done, s));
        fake.Work.Clear();
        var replay = await fake.Runner.RunAsync("短片.mkv", new(), fake, Ct);
        Assert.Empty(fake.Work);
        Assert.Equal(first.OutputFiles, replay.OutputFiles);
        await fake.Runner.RunAsync("短片.mkv", new(FromStage: StageName.Analyze), fake, Ct);
        Assert.Equal(Stages.Where(s => s >= StageName.Analyze), fake.Work);
        fake.Work.Clear();
        await fake.Runner.RunAsync("短片.mkv", new(TargetLanguage: "en", FromStage: StageName.Export), fake, Ct);
        Assert.Equal(Stages.Where(s => s >= StageName.Analyze), fake.Work);
    }

    [Fact]
    public async Task CancellationResumesAtFirstUnfinishedStage()
    {
        var fake = new FakeStages();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        fake.During = s => { if (s == StageName.Segment) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fake.Runner.RunAsync("短片.mkv", new(), fake, cancel.Token));
        Assert.Equal(Stages.Take(3), fake.Saved.Keys);
        Assert.Equal(PipelineSignal.Canceled, fake.Events.Last().Signal);
        fake.Work.Clear();
        fake.During = null;
        var result = await fake.Runner.RunAsync("短片.mkv", new(), fake, Ct);
        Assert.Equal(PipelineOutcome.Completed, result.Outcome);
        Assert.Equal(Stages.Skip(3), fake.Work);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BudgetSpansLlmStagesAndSttIsReportedSeparately(bool enough)
    {
        var fake = new FakeStages { Charge = true };
        var result = await fake.Runner.RunAsync("短片.mkv", new(MaxCost: enough ? .60m : .59m), fake, Ct);
        Assert.Single(fake.Budgets);
        Assert.Equal(enough ? .63m : .43m, result.TotalCost);
        Assert.Equal(enough ? PipelineOutcome.Completed : PipelineOutcome.Failed, result.Outcome);
        Assert.Equal(enough ? PipelineFailure.None : PipelineFailure.Budget, result.Failure);
        Assert.Equal(enough ? PipelineSignal.None : PipelineSignal.Failed, fake.Events.Last().Signal);
        Assert.Equal(enough ? StageStatus.Done : StageStatus.Failed, result.Stages[StageName.Translate]);
        Assert.Equal(enough ? StageStatus.Done : StageStatus.Pending, result.Stages[StageName.Export]);
        Assert.Equal(result.TotalCost, fake.Events.Last().TotalCost);
        Assert.True(fake.Events.Zip(fake.Events.Skip(1)).All(p => p.First.TotalCost <= p.Second.TotalCost));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(StageName.Extract)]
    [InlineData(StageName.Analyze)]
    public async Task BatchNoWaitResumesCollectionBeforeExport(StageName? from)
    {
        var fake = new FakeStages();
        var options = new PipelineOptions(FromStage: from, Batch: true, NoWait: true);
        var waiting = await fake.Runner.RunAsync("短片.mkv", options, fake, Ct);
        Assert.Equal(PipelineOutcome.WaitingForCloud, waiting.Outcome);
        Assert.Equal(PipelineSignal.WaitingForCloud, fake.Events.Last().Signal);
        Assert.Equal(StageStatus.Running, waiting.Stages[StageName.Translate]);
        Assert.Equal(StageStatus.Pending, waiting.Stages[StageName.Export]);
        Assert.Empty(waiting.OutputFiles);
        fake.Work.Clear();
        var finished = await fake.Runner.RunAsync("短片.mkv", options, fake, Ct);
        Assert.Equal([StageName.Translate, StageName.Export], fake.Work);
        Assert.Equal(1, fake.Submitted);
        Assert.Equal(PipelineOutcome.Completed, finished.Outcome);
        Assert.Equal(["短片.ass"], finished.OutputFiles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedExportResumesWithoutPayingForForcedTranslationAgain(bool batch)
    {
        var fake = new FakeStages { Charge = true };
        var options = new PipelineOptions(FromStage: StageName.Translate, Batch: batch, NoWait: batch);
        fake.During = s => { if (s == StageName.Export) throw new IOException("目标只读"); };
        if (batch) Assert.Equal(PipelineOutcome.WaitingForCloud, (await fake.Runner.RunAsync("短片.mkv", options, fake, Ct)).Outcome);
        Assert.Equal(PipelineOutcome.Failed, (await fake.Runner.RunAsync("短片.mkv", options, fake, Ct)).Outcome);
        int translated = fake.Work.Count(s => s == StageName.Translate);
        fake.During = null;
        var retried = await fake.Runner.RunAsync("短片.mkv", options, fake, Ct);
        Assert.Equal(batch ? 1 : 0, fake.Submitted);
        Assert.Equal(translated, fake.Work.Count(s => s == StageName.Translate));
        Assert.Equal(PipelineOutcome.Completed, retried.Outcome);
        Assert.Equal(0m, retried.TotalCost);
    }

    [Fact]
    public async Task EarlierForcedStagesResumeAtFirstUnfinishedStage()
    {
        var fake = new FakeStages();
        await fake.Runner.RunAsync("短片.mkv", new(), fake, Ct);
        var options = new PipelineOptions(FromStage: StageName.Vad);
        fake.Work.Clear();
        fake.During = s => { if (s == StageName.Analyze) throw new IOException("分析中断"); };
        Assert.Equal(PipelineOutcome.Failed, (await fake.Runner.RunAsync("短片.mkv", options, fake, Ct)).Outcome);
        Assert.Equal([StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Analyze], fake.Work);
        fake.Work.Clear();
        fake.During = null;
        Assert.Equal(PipelineOutcome.Completed, (await fake.Runner.RunAsync("短片.mkv", options, fake, Ct)).Outcome);
        Assert.Equal([StageName.Analyze, StageName.Translate, StageName.Export], fake.Work);
    }

    [Fact]
    public async Task RejectsIncompatibleModesBeforeWork()
    {
        var fake = new FakeStages();
        await Assert.ThrowsAsync<ArgumentException>(() => fake.Runner.RunAsync("短片.mkv", new(Batch: true, Realtime: true), fake, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => fake.Runner.RunAsync("短片.mkv", new(NoWait: true), fake, Ct));
        Assert.Empty(fake.Work);
    }

    [Fact]
    public async Task SourceOnlySkipsAnalyzeAndTranslateAndRejectsInapplicableFromStage()
    {
        var fake = new FakeStages();
        var options = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly)) { Proofread = false };
        StageName[] expected = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Export];

        foreach (var skipped in new[] { StageName.Analyze, StageName.Translate })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                fake.Runner.RunAsync("短片.mkv", options with { FromStage = skipped }, fake, Ct));
            Assert.Equal($"当前布局只出原文，不需要{Workspace.WorkspaceProgress.Name(skipped)}。", error.Message);
        }
        var proofreadOffError = await Assert.ThrowsAsync<ArgumentException>(() =>
            fake.Runner.RunAsync("短片.mkv", options with { FromStage = StageName.Proofread }, fake, Ct));
        Assert.Equal("当前设置下不需要校对原文。", proofreadOffError.Message);
        var bilingualProofreadError = await Assert.ThrowsAsync<ArgumentException>(() =>
            fake.Runner.RunAsync("短片.mkv", new(FromStage: StageName.Proofread), fake, Ct));
        Assert.Equal("当前设置下不需要校对原文。", bilingualProofreadError.Message);
        Assert.Empty(fake.Work);
        Assert.Empty(fake.Events);

        var result = await fake.Runner.RunAsync("短片.mkv", options, fake, Ct);
        Assert.Equal(PipelineOutcome.Completed, result.Outcome);
        Assert.Equal(expected, fake.Work);
        Assert.Equal(expected, result.Stages.Keys);
        Assert.DoesNotContain(StageName.Analyze, result.Stages.Keys);
        Assert.DoesNotContain(StageName.Translate, result.Stages.Keys);
        Assert.Equal(expected, fake.Events.Where(e => e.Event == PipelineEvent.Started).Select(e => e.Stage));
        Assert.Equal(expected, fake.Events.Where(e => e.Event == PipelineEvent.Ended).Select(e => e.Stage));

        // 仅原文强制从断句重跑且导出失败后，续跑只重跑导出，不重复断句也不执行分析与翻译。
        var forced = options with { FromStage = StageName.Segment };
        fake.Work.Clear();
        fake.During = s => { if (s == StageName.Export) throw new IOException("导出失败"); };
        Assert.Equal(PipelineOutcome.Failed, (await fake.Runner.RunAsync("短片.mkv", forced, fake, Ct)).Outcome);
        Assert.Equal([StageName.Segment, StageName.Export], fake.Work);
        fake.Work.Clear();
        fake.During = null;
        var retried = await fake.Runner.RunAsync("短片.mkv", forced, fake, Ct);
        Assert.Equal(PipelineOutcome.Completed, retried.Outcome);
        Assert.Equal([StageName.Export], fake.Work);
        Assert.Equal(expected, retried.Stages.Keys);
    }

    [Fact]
    public async Task SourceOnlyCollectsPendingCloudBatchWithoutRunningAnalyze()
    {
        var fake = new FakeStages { CloudSubmitted = true };
        var options = new PipelineOptions(Batch: true, Export: new(SubtitleLayout.SourceOnly));
        var result = await fake.Runner.RunAsync("短片.mkv", options, fake, Ct);
        Assert.Equal(PipelineOutcome.Completed, result.Outcome);
        Assert.Contains(StageName.Translate, fake.Work);
        Assert.DoesNotContain(StageName.Analyze, fake.Work);
        Assert.Contains(StageName.Translate, result.Stages.Keys);
        Assert.DoesNotContain(StageName.Analyze, result.Stages.Keys);
    }
}
