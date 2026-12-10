using Video2Subtitle.Core.Asr;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class TokenNormalizerTests
{
    [Theory]
    [InlineData("mai25_auto", 8)]
    [InlineData("mai25_chunk300", 32)]
    [InlineData("mai25_clean_b", 2)]
    public void JapaneseKeepsRealEndsAndSegmentHints(string name, int segmentCount)
    {
        var response = Fixture(name);
        var tokens = TokenNormalizer.Normalize(response, 12000);
        Assert.All(tokens, t => Assert.NotNull(t.EndMs));
        Assert.Contains(tokens, t => t.PunctAfter.Contains('。'));
        Assert.Equal(12000 + (long)(1000 * response.Words[0].Start), tokens[0].StartMs);
        Assert.Equal(segmentCount, tokens.Count(t => t.SegmentBreakAfter));
        foreach (var segment in response.Segments)
            Assert.True(tokens.Last(t => t.StartMs < 12000 + segment.End * 1000).SegmentBreakAfter);
    }

    [Fact]
    public void ChineseIgnoresLegacyOffsetAndDiscardsFixedEnds()
    {
        var tokens = TokenNormalizer.Normalize(Fixture("mai2_zh"), 14000);
        Assert.All(tokens, t => Assert.Null(t.EndMs));
        Assert.Equal(16480, tokens[0].StartMs);
        Assert.Equal(("馆", "，"), (tokens[4].Text, tokens[4].PunctAfter));
    }

    [Fact]
    public void EnglishSeparatesTrailingPunctuationAndRetainsEnds()
    {
        var tokens = TokenNormalizer.Normalize(Fixture("mai2_en"), 22000);
        Assert.Equal(("But", 22640L, 22800L), (tokens[0].Text, tokens[0].StartMs, tokens[0].EndMs));
        Assert.Contains(tokens, t => t.Text == "great" && t.PunctAfter == "?");
        Assert.Contains(tokens, t => t.Text == "I'm" && t.PunctAfter == "");
        Assert.All(tokens, t => Assert.NotNull(t.EndMs));
    }

    [Fact]
    public void PunctuationUsesContentAndSegmentEndsAreExclusive()
    {
        var response = new SttResponse
        {
            Words = [new("。", 0, .08m), new(" ", 0, 0), new("  “go!” ", .1m, .1m, "A"),
                new("🎵", .2m, .28m), new("3,", .3m, .4m, "B")],
            Segments = [new(0, .3m)]
        };
        var tokens = TokenNormalizer.Normalize(response, 1000);
        Assert.Collection(tokens, t => Assert.Equal(new("“go", 1100, 1100, "!”🎵", "A", true), t),
            t => Assert.Equal(new("3", 1300, 1400, ",", "B"), t));
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(8, false)]
    public void FixedEndsUseOnlyCjkAndApplyToWholeChunk(int fixedCount, bool unknown)
    {
        var words = Enumerable.Range(0, 10).Select(i => new SttWord("人", i, i + (i < fixedCount ? .079m : .12m)))
            .Append(new("end", 11, 11.5m)).ToArray();
        var tokens = TokenNormalizer.Normalize(new() { Words = words, Segments = [] }, 0);
        Assert.All(tokens, t => Assert.Equal(unknown, t.EndMs is null));
    }

    [Fact]
    public void ChunkWithoutSpeechMayOmitWords()
    {
        // MAI-Transcribe 对只有音乐的块返回空 text，并省略 words。
        var silent = SttResponse.Parse("""{"text":"","usage":{"seconds":9,"cost":0.00025},"language":"unk","duration":8.93,"segments":[{"id":0,"start":0,"end":8.929,"text":""}]}""");
        Assert.Empty(silent.Words);
        Assert.Equal(0.00025m, silent.Usage?.Cost);
        Assert.Empty(TokenNormalizer.Normalize(silent, 590175));

        // 只放宽「text 为空且省略 words」：有文字却缺 words 仍是格式错误，words 为空数组照旧接受
        Assert.Throws<System.Text.Json.JsonException>(() => SttResponse.Parse("""{"text":"こんにちは","segments":[{"start":0,"end":2}]}"""));
        Assert.Empty(SttResponse.Parse("""{"text":"♪","words":[],"segments":[{"start":0,"end":2}]}""").Words);
        Assert.Empty(SttResponse.Parse("""{"text":"","words":null,"segments":[]}""").Words);
        Assert.Throws<System.Text.Json.JsonException>(() => SttResponse.Parse("""{"text":"","words":[]}"""));
    }

    private static SttResponse Fixture(string name) =>
        SttResponse.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "stt", name + ".json")));
}
