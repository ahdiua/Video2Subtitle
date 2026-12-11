using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ChunkTests
{
    private static VadResult Vad(long duration, params SpeechInterval[] speech) =>
        new(duration, 32, Enumerable.Repeat((byte)180, (int)((duration + 31) / 32)).ToArray(), speech);

    [Fact]
    public void LongestSilenceInWindowWinsWithClampedPadding()
    {
        var vad = Vad(850000, new(0, 271000), new(273000, 295000), new(305000, 335000),
            new(390000, 596000), new(604000, 850000));
        var chunks = ChunkPlanner.Plan(vad);
        Assert.Equal(3, chunks.Length);
        Assert.Equal(new("000", 0, 300000, 0, 302000, CutQuality.Silence), chunks[0]);
        Assert.Equal(new("001", 300000, 600000, 298000, 602000, CutQuality.Silence), chunks[1]);
        Assert.Equal(new("002", 600000, 850000, 598000, 850000, CutQuality.End), chunks[2]);
    }

    [Fact]
    public void PoorCutUsesLowestFrameWhenSilenceIsTooShort()
    {
        var vad = Vad(400000, new(0, 299900), new(300100, 400000));
        vad.Probabilities[9000] = 1;
        var first = ChunkPlanner.Plan(vad)[0];
        Assert.Equal((288000L, CutQuality.Poor), (first.CoreEndMs, first.CutQuality));
    }

    [Fact]
    public void ShortAndEmptyAudioNeedNoCut()
    {
        Assert.Equal(new("000", 0, 1200, 0, 1200, CutQuality.End), Assert.Single(ChunkPlanner.Plan(Vad(1200))));
        Assert.Empty(ChunkPlanner.Plan(Vad(0)));
    }

    [Fact]
    public void RecursiveSplitUsesInternalSilencePreservesEndQualityAndStopsAtMinimum()
    {
        var vad = Vad(120000, new(0, 59000), new(61000, 120000));
        var parent = Assert.Single(ChunkPlanner.Plan(vad));
        var children = ChunkPlanner.Split(vad, parent);
        Assert.Equal(new("000.0", 0, 60000, 0, 62000, CutQuality.Silence), children[0]);
        Assert.Equal(new("000.1", 60000, 120000, 58000, 120000, CutQuality.End), children[1]);
        var small = ChunkPlanner.Split(vad, children[0]);
        Assert.Equal(new("000.0.0", 0, 30000, 0, 32000, CutQuality.Poor), small[0]);
        Assert.Equal(CutQuality.Silence, small[1].CutQuality);
        Assert.Empty(ChunkPlanner.Split(vad, small[0]));
        Assert.Empty(ChunkPlanner.Split(vad, children[1] with { CoreStartMs = 60001 }));
    }

    [Fact]
    public void ShortTailStaysWithTheLastChunk()
    {
        // 剩余 316 秒：不超过目标 + 60 秒，整段作为最后一块，不再切出几秒的尾巴。
        var vad = Vad(599104, new(0, 280000), new(283000, 585246));
        var chunks = ChunkPlanner.Plan(vad);
        Assert.Equal(2, chunks.Length);
        Assert.Equal((283000L - 1500, 599104L, CutQuality.End), (chunks[1].CoreStartMs, chunks[1].CoreEndMs, chunks[1].CutQuality));

        // 剩余更长时切点受限：不限制会切在 603–606 秒的静音中间、只剩 55.5 秒；现在最后一块至少 60 秒。
        var longer = ChunkPlanner.Plan(Vad(660000, new(0, 280000), new(283000, 603000), new(606000, 660000)));
        Assert.Equal(3, longer.Length);
        Assert.True(longer[2].CoreEndMs - longer[2].CoreStartMs >= 60000);
        Assert.Equal(CutQuality.End, longer[2].CutQuality);
    }

    [Fact]
    public async Task ChunkWithoutSpeechIsNotSentUnlessVadFoundNoSpeechAnywhere()
    {
        var dir = Directory.CreateTempSubdirectory("v2s-chunks-");
        try
        {
            string ffmpeg = Path.Combine(dir.FullName, "ffmpeg.exe");
            File.WriteAllBytes(ffmpeg, [1]);
            var extractor = new AudioExtractor(new ToolLocator(new AppSettings { FfmpegPath = ffmpeg }), new FileRunner());
            AudioChunk[] plan = [new("000", 0, 300000, 0, 302000, CutQuality.Silence),
                new("001", 300000, 400000, 298000, 400000, CutQuality.End)];

            async Task<(int Calls, int Tokens, string Log)> RunAsync(string name, VadResult vad)
            {
                var paths = new ProjectPaths(Path.Combine(dir.FullName, name));
                Directory.CreateDirectory(paths.DirectoryPath);
                var transcriber = new Transcriber();
                var worker = new ChunkTranscription(paths, "hash", new("model", "ja", "verbatim", []), vad, new(),
                    extractor, transcriber, null, true);
                var merged = await worker.RunAsync(plan, TestContext.Current.CancellationToken);
                return (transcriber.Calls, merged.Tokens.Length, File.Exists(paths.SttLog) ? File.ReadAllText(paths.SttLog) : "");
            }

            var skipped = await RunAsync("skipped", Vad(400000, new SpeechInterval(1000, 290000)));
            Assert.Equal((1, 1), (skipped.Calls, skipped.Tokens));
            Assert.Contains("\"chunk\":\"001\"", skipped.Log);
            Assert.Contains("无人声", skipped.Log);

            // 人声延伸到第二块的前置余量里，仍要发送。
            var edge = await RunAsync("edge", Vad(400000, new SpeechInterval(1000, 298500)));
            Assert.Equal((2, 2), (edge.Calls, edge.Tokens));
            Assert.DoesNotContain("无人声", edge.Log);

            // 全片都没有人声时不信任 VAD，全部发送。
            var silent = await RunAsync("silent", Vad(400000));
            Assert.Equal((2, 2), (silent.Calls, silent.Tokens));

            // 已有缓存（付过费的结果）时照用，不按 VAD 丢弃
            var reused = await RunAsync("silent", Vad(400000, new SpeechInterval(1000, 290000)));
            Assert.Equal((0, 2), (reused.Calls, reused.Tokens));
            Assert.DoesNotContain("无人声", reused.Log);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(990, 1010)]
    [InlineData(1010, 990)]
    public void BoundaryJitterKeepsOneNormalizedWord(int leftStart, int rightStart)
    {
        var merged = AtBoundary([new("「Ａ」", leftStart)], [new("a", rightStart, PunctAfter: "!")]);
        Assert.Equal(1, merged.DuplicateCount);
        Assert.Equal(new("a", rightStart, PunctAfter: "!", SegmentBreakAfter: true), Assert.Single(merged.Tokens));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoundaryAlignmentPreservesRepeatedKanaAndChoosesClosest(bool bothRepeated)
    {
        var merged = AtBoundary([new("あ", 810), new("あ", 990)],
            bothRepeated ? [new("あ", 820), new("あ", 1010)] : [new("あ", 1010)]);
        Assert.Equal(bothRepeated ? 2 : 1, merged.DuplicateCount);
        Assert.Equal([810L, 1010L], merged.Tokens.Select(t => t.StartMs));
        Assert.All(merged.Tokens, t => Assert.True(t.EndMs == null && t.SegmentBreakAfter));
    }

    [Fact]
    public void UnmatchedBoundaryWordsKeepCoreOwnershipAndStableOrder()
    {
        var merged = AtBoundary([new("x", 990), new("discard", 1000)],
            [new("discard", 990), new("y", 1000), new("z", 1000)]);
        Assert.Equal(["x", "discard", "y", "z"], merged.Tokens.Select(t => t.Text));
        Assert.Equal(1, merged.DuplicateCount);
    }

    [Fact]
    public void DifferentTextAtSameStartUsesOnlyTheCoreOwner()
    {
        var merged = AtBoundary([new("one", 990), new("two", 1010)], [new("三", 990), new("四", 1010)]);
        Assert.Equal(0, merged.DuplicateCount);
        Assert.Equal(["one", "四"], merged.Tokens.Select(t => t.Text));
    }

    private static MergeResult AtBoundary(Models.Token[] left, Models.Token[] right) =>
        ChunkMerger.Merge([new(new("0", 0, 1000, 0, 1500, CutQuality.Poor), left),
            new(new("1", 1000, 2000, 500, 2000, CutQuality.End), right)]);


    private sealed class FileRunner : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            await File.WriteAllBytesAsync(request.ArgumentList[^1], [1], ct);
            return new(0, "", "");
        }
    }

    private sealed class Transcriber : ITranscriber
    {
        private const string Raw = """{"words":[{"word":"はい","start":5,"end":5.5}],"segments":[{"start":0,"end":6}]}""";
        private int calls;
        public int Calls => calls;
        public Task<TranscriptionResponse> TranscribeAsync(string chunkAudioPath, SttOptions options, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new TranscriptionResponse(Raw, SttResponse.Parse(Raw), "gen"));
        }
    }

    [Fact]
    public void MergeOwnsExactBoundaryOnceAndPreservesRepeatedKana()
    {
        var left = new AudioChunk("0", 0, 1000, 0, 1500, CutQuality.Silence);
        var right = new AudioChunk("1", 1000, 2000, 500, 2000, CutQuality.End);
        var result = ChunkMerger.Merge([
            new(right, [new("old", 990), new("あ", 1000), new("あ", 1025, PunctAfter: "！")]),
            new(left, [new("old", 990), new("A", 1000), new("A", 1029)])]);
        Assert.Equal(1, result.DuplicateCount);
        Assert.Collection(result.Tokens, t => Assert.Equal(new("old", 990, SegmentBreakAfter: true), t),
            t => Assert.Equal(new("あ", 1000), t),
            t => Assert.Equal(new("あ", 1025, PunctAfter: "！", SegmentBreakAfter: true), t));
    }
}
