using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class SegmentationTests
{
    [Fact]
    public void ForcedBoundariesIncludeThresholdsAndPreserveShortGroups()
    {
        Token[] tokens = [new("あ",0,100,"。"), new("い",349,400,"?"), new("う",650,680),
            new("え",1680,1700,Speaker:"甲"), new("お",1701,1800,Speaker:"乙", SegmentBreakAfter:true),
            new("か",1801,1900,Speaker:"乙"), new("き",2900,3000,Speaker:"乙")];
        Assert.Equal([new(0, 2), new(2, 3), new(3, 4), new(4, 5), new(5, 6), new(6, 7)], PreSplitter.Groups(tokens, new()));
    }

    [Fact]
    public void IcuAndFallbackUseUtf16TokenOffsets()
    {
        // 发布的三个平台（Windows、Linux、macOS）都要能加载系统 ICU，否则断句退化为规则。
        Assert.True(WordBreaker.IcuAvailable);
        var offsets = WordBreaker.IcuWords("東京都に行く");
        Assert.Contains(0, offsets);
        Assert.Contains(6, offsets);
        Assert.True(offsets.Count > 2);
        Assert.Equal(7, WordBreaker.IcuWords("𠮷野家に行く").Max()); // 代理对按 UTF-16 计，末尾边界 = Length
        Token[] tokens = [new("東",0),new("京",100),new("は",200),new("あ",300),new("か",400,420,"、"),
            new("ね",500,520),new("る",820,850,"。"),new("か",851)];
        List<string> messages = [];
        var breaker = new WordBreaker(messages.Add, false);
        var group = new SplitGroup(1, new(0, tokens.Length), tokens, breaker);
        Assert.Equal(BoundaryQuality.Character, group.Quality[1]);
        Assert.Equal(BoundaryQuality.Word, group.Quality[2]);
        Assert.Equal(BoundaryQuality.Word, group.Quality[3]);
        Assert.Equal(BoundaryQuality.Comma, group.Quality[5]);
        Assert.Equal(BoundaryQuality.Pause, group.Quality[6]);
        Assert.Equal(BoundaryQuality.Sentence, group.Quality[7]);
        _ = new SplitGroup(2, new(0, 2), tokens, breaker);
        Assert.Single(messages);
    }

    [Fact]
    public void DynamicProgrammingPrefersPunctuationAndMergesWithinHardLimit()
    {
        var tokens = Enumerable.Range(0, 8).Select(i => new Token("き", i * 500, i * 500 + 400, i == 3 ? "。" : "")).ToArray();
        var group = new SplitGroup(1, new(0, 8), tokens, new WordBreaker());
        var dp = new DpSplitter(tokens, group, new() { SourceSoftLimit = 5, SourceHardLimit = 6 });
        Assert.Equal([new(0, 4), new(4, 8)], dp.Split(group.Span));
        List<TokenSpan> pieces = [new(0, 4), new(4, 5), new(5, 8)];
        dp.MergeShort(pieces);
        Assert.Equal([new(0, 4), new(4, 8)], pieces);
        Assert.Throws<InvalidDataException>(() =>
        {
            Token[] words = [new("abcdefg", 0, 1000)];
            var g = new SplitGroup(1, new(0, 1), words, new WordBreaker());
            new DpSplitter(words, g, new() { SourceHardLimit = 6 }).Split(g.Span);
        });
    }

    [Fact]
    public void RandomSequencesPreserveTokensTimeAndHardLimits()
    {
        var random = new Random(20261206);
        var media = new MediaInfo { FrameRateNum = 24000, FrameRateDen = 1001 };
        var settings = new AppSettings();
        for (int run = 0; run < 150; run++)
        {
            var options = run % 2 == 0 ? settings.Anime : settings.Lecture;
            long time = 0;
            var tokens = Enumerable.Range(0, random.Next(1, 150)).Select(i =>
            {
                long start = time;
                time += random.Next(1, 1200);
                string text = run % 2 == 0 ? "字" : "word";
                return new Token(text, start, time - random.Next(0, (int)(time - start)), i % 13 == 0 ? "。" : "",
                    SegmentBreakAfter: random.Next(13) == 0);
            }).ToArray();
            List<Cue> cues = [];
            foreach (var span in PreSplitter.Groups(tokens, options))
            {
                var g = new SplitGroup(1, span, tokens, new WordBreaker());
                var dp = new DpSplitter(tokens, g, options);
                var pieces = dp.Split(span);
                dp.MergeShort(pieces);
                foreach (var s in pieces) cues.Add(new() { Id = cues.Count + 1, TokenStart = s.Start, TokenEnd = s.End, Source = g.Slice(s.Start, s.End) });
            }
            TimingPolisher.Polish(cues, tokens, new(time, 32, [], []), media, options);
            int covered = 0;
            long end = -84;
            foreach (var cue in cues)
            {
                Assert.Equal(covered, cue.TokenStart);
                Assert.True(cue.TokenEnd > cue.TokenStart);
                Assert.InRange(SplitGroup.Length(cue.Source), 1, options.SourceHardLimit);
                Assert.InRange(cue.EndMs - cue.StartMs, 1, options.MaxDurationMs);
                Assert.True(cue.StartMs - end >= 84);
                covered = cue.TokenEnd;
                end = cue.EndMs;
            }
            Assert.Equal(tokens.Length, covered);
        }
    }

    [Fact]
    public void PolishSnapsCjkBorrowsSilenceChainsAndFlagsCrowdedSpeech()
    {
        Token[] tokens = [new("日",200,250),new("かな",2600,2700),new("two",3900,4300),
            new("manycharacters",4400,4440),new("終",4700,null)];
        var cues = tokens.Select((t, i) => new Cue { Id = i + 1, TokenStart = i, TokenEnd = i + 1, Source = t.Text }).ToArray();
        TimingPolisher.Polish(cues, tokens, new(8000, 32, [], [new SpeechInterval(100, 1500)]),
            new() { FrameRateNum = 25 }, new() { StartLeadMs = 100 });
        Assert.Equal((100L, 1500L), (cues[0].StartMs, cues[0].EndMs));
        Assert.Equal(3720, cues[1].EndMs);
        Assert.True(cues[3].Flags.HasFlag(CueFlags.TooShort));
        Assert.DoesNotContain(cues, c => c.Flags.HasFlag(CueFlags.TooFast));
        cues[3].Translation = "这句译文需要更多阅读时间";
        TimingPolisher.Polish(cues, tokens, new(8000, 32, [], [new SpeechInterval(100, 1500)]),
            new() { FrameRateNum = 25 }, new() { StartLeadMs = 100 });
        Assert.True(cues[3].Flags.HasFlag(CueFlags.TooFast));
        Assert.Equal(5600, cues[4].EndMs);
    }

    [Fact]
    public void AssSeparatesDialogueSongsAndEffectsAndMatchesBoundariesOnce()
    {
        var reference = SplitReference.Parse([
            "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text",
            "Comment: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,备注",
            "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,{\\i1}一,二",
            "Dialogue: 0,0:00:01.25,0:00:02.00,Default,,0,0,0,,三",
            "Dialogue: 0,0:00:02.00,0:00:03.00,Default,,0,0,0,,{\\pos(1,0)}特效",
            "Dialogue: 0,0:00:03.00,0:00:04.00,ed jp,,0,0,0,,歌"]);
        Assert.Equal("一,二", reference.Dialogue[0].Text);
        Assert.Equal(2, reference.Dialogue.Length);
        Assert.Single(reference.Songs);
        long[] starts = [0, 1000, 1020, 3200];
        var cues = starts.Select((t, i) => new Cue { Id = i, Source = "あ", StartMs = t, EndMs = t + 100, TokenStart = i, TokenEnd = i + 1 }).ToArray();
        Assert.Equal((1, 2, 1), reference.Boundaries(new(cues, [], [], [new(0, 0, 4000)], starts[1..])));
        Assert.Empty(SplitReference.Match([999], [1250]));
    }

    [Fact]
    public void BoundaryFingerprintIncludesQualityAndGroupDelimiters()
    {
        Token[] tokens = [new("字", 0, 100), new("字", 400, 500), new("字", 550, 600)];
        var breaker = new WordBreaker(_ => { }, false);
        var pause = new SplitGroup(1, new(0, 3), tokens, breaker);
        tokens[0] = tokens[0] with { PunctAfter = "、" };
        var comma = new SplitGroup(1, new(0, 3), tokens, breaker);
        Assert.Equal(pause.Candidates, comma.Candidates);
        Assert.NotEqual(ProjectSegmentation.BoundaryHash([pause]), ProjectSegmentation.BoundaryHash([comma]));
        Assert.NotEqual(ProjectSegmentation.BoundaryHash([comma]), ProjectSegmentation.BoundaryHash(
            [new(1, new(0, 1), tokens, breaker), new(2, new(1, 3), tokens, breaker)]));
        var words = "東京大学医学部附属病院".Select((c, i) => new Token(c.ToString(), i * 100)).ToArray();
        var span = new TokenSpan(0, words.Length);
        var icu = new SplitGroup(1, span, words, new WordBreaker());
        var fallback = new SplitGroup(1, span, words, breaker);
        Assert.NotEmpty(icu.Candidates);
        Assert.Empty(fallback.Candidates);
        Assert.NotEqual(ProjectSegmentation.BoundaryHash([icu]), ProjectSegmentation.BoundaryHash([fallback]));
    }

    [Fact]
    public void LastCueBorrowsVideoTailAfterShortAudioEnds()
    {
        Token[] tokens = [new("尾", 9900, 10000)];
        var cue = new Cue { Id = 1, TokenStart = 0, TokenEnd = 1, Source = "尾" };
        TimingPolisher.Polish([cue], tokens, new(10000, 32, [], []), new() { DurationMs = 15000 },
            new() { StartLeadMs = 0 });
        Assert.Equal((9900L, 10900L), (cue.StartMs, cue.EndMs));
        Assert.False(cue.Flags.HasFlag(CueFlags.TooShort));
        // 加上音轨偏移，最后一个 token 恰好落在音轨终点，视频仍有余量。
        tokens[0] = new("尾", 10000, 10000);
        TimingPolisher.Polish([cue], tokens, new(10000, 32, [], []), new() { DurationMs = 15000, AudioOffsetMs = 200 },
            new() { StartLeadMs = 0 });
        Assert.Equal((10200L, 11200L), (cue.StartMs, cue.EndMs));
    }

    [Fact]
    public void ForcedStartsMaximizeMatchesThenMinimizeTotalDeviation()
    {
        var reference = new SplitReference([new(0, 700, "一"), new(790, 990, "二"), new(1000, 2000, "三")], []);
        var result = new SplitResult([], [], [], [new(0, 0, 990), new(1, 1000, 2000)], [790]);
        Assert.Equal((1, 1, 1), reference.Boundaries(result));
        Assert.Equal([0, 1], SplitReference.Match([200, 400], [0, 210]));
    }

    [Fact]
    public void TimingClampsLongWordAndReservesFrameGapAtEndOfMedia()
    {
        Token[] tokens = [new("long", 1000, 11000), new("a", 11990), new("b", 11999)];
        var cues = tokens.Select((t, i) => new Cue
        {
            Id = i, Source = t.Text, TokenStart = i, TokenEnd = i + 1
        }).ToArray();
        TimingPolisher.Polish(cues, tokens, new(12000, 32, [], []), new() { AudioOffsetMs = -100 },
            new() { StartLeadMs = 0 });
        Assert.Equal((900L, 7900L), (cues[0].StartMs, cues[0].EndMs));
        Assert.Equal(84, cues[2].StartMs - cues[1].EndMs);
        Assert.Equal(11900, cues[2].EndMs);
    }
}
