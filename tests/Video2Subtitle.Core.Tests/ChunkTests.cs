using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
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
    public void MergeOwnsExactBoundaryOnceAndCountsOnlyDefensiveDuplicates()
    {
        var left = new AudioChunk("0", 0, 1000, 0, 1500, CutQuality.Silence);
        var right = new AudioChunk("1", 1000, 2000, 500, 2000, CutQuality.End);
        var result = ChunkMerger.Merge([
            new(right, [new("old", 990), new("A", 1000), new("A", 1029, PunctAfter: "！"), new("A", 1030)]),
            new(left, [new("old", 990), new("A", 1000), new("A", 1029)])]);
        Assert.Equal(1, result.DuplicateCount);
        Assert.Collection(result.Tokens, t => Assert.Equal(new("old", 990, SegmentBreakAfter: true), t),
            t => Assert.Equal(new("A", 1000, PunctAfter: "！"), t),
            t => Assert.Equal(new("A", 1030, SegmentBreakAfter: true), t));
    }
}
