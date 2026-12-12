using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LlmSplitterTests
{
    internal sealed class Fake(Func<LlmRequest, string> generate) : ILlmClient
    {
        internal List<LlmRequest> Requests { get; } = [];
        public Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (Requests) Requests.Add(request);
            string json = generate(request);
            var value = JsonSerializer.Deserialize(json, type)!;
            return Task.FromResult(new LlmResult<T>(value, json, new(10, 10, 3, 0), .01m, TimeSpan.Zero, "mock", null, "STOP", 1));
        }
    }

    private static SplitGroup Group(int id, int size)
    {
        var tokens = Enumerable.Range(0, size).Select(i => new Token("は", i * 100, i * 100 + 100)).ToArray();
        return new(id, new(0, size), tokens, new WordBreaker());
    }

    [Theory]
    [InlineData("[2,1]")]
    [InlineData("[1,1]")]
    [InlineData("[64]")]
    public async Task IdsRetryOnlyFailedGroupsAndRejectInvalidIds(string invalid)
    {
        var fake = new Fake(_ => """{"groups":[{"id":1,"cuts":[51]},{"id":2,"cuts":INVALID}]}""".Replace("INVALID", invalid));
        var result = await new LlmSplitter(fake, LlmRoute.SplitDefault, SplitFormat.Ids, new())
            .RunAsync([Group(1, 60), Group(2, 4), Group(3, 2)], TestContext.Current.CancellationToken);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Contains("⟦#51⟧", fake.Requests[0].User);
        Assert.DoesNotContain("⟦#51⟧", fake.Requests[1].User);
        Assert.Equal([51], result.Groups[0].Cuts);
        Assert.True(result.Groups[0].FirstPass);
        Assert.All(result.Groups.Skip(1), g => Assert.True(g.Dp));
        Assert.Equal(.02m, result.Cost);
    }

    [Theory]
    [InlineData("ＡＢ|ＣＤＥ", true, false, false)]
    [InlineData("AB|CDE", false, false, false)]
    [InlineData("ＸＢ|ＣＤＥ", false, true, false)]
    [InlineData("ＸＹ|ＣＤＥ", false, true, true)]
    [InlineData("Ａ|ＸＣＤＥ", false, true, true)]
    public async Task PipeDistinguishesExactNormalizedMappedAndAmbiguous(string text, bool exact, bool lcs, bool dp)
    {
        var tokens = "ＡＢＣＤＥ".Select((c, i) => new Token(c.ToString(), i * 100)).ToArray();
        // 使用 CJK 混合文本检查跨 token 空白规范化。
        var group = new SplitGroup(1, new(0, 5), tokens, new WordBreaker());
        if (exact) text = "Ａ Ｂ| Ｃ Ｄ Ｅ";
        var fake = new Fake(_ => $$"""{"groups":[{"id":1,"text":"{{text}}"}]}""");
        var result = await new LlmSplitter(fake, LlmRoute.SplitDefault, SplitFormat.Pipe, new()).RunAsync([group], TestContext.Current.CancellationToken);
        var choice = Assert.Single(result.Groups);
        Assert.Equal((exact, lcs, dp), (choice.Exact, choice.Lcs, choice.Dp));
        if (!dp) Assert.Equal([2], choice.Cuts);
    }

    [Fact]
    public async Task UnknownIdsKeepValidAnswersAndRetryOnlyInvalidRequestedGroups()
    {
        var fake = new Fake(request => request.User.Contains("缺失", StringComparison.Ordinal)
            ? """{"groups":[{"id":3,"cuts":[]},{"id":2,"cuts":[]},{"id":98,"cuts":[]}]}"""
            : """{"groups":[{"id":1,"cuts":[1]},{"id":99,"cuts":[]},{"id":2,"cuts":[]},{"id":2,"cuts":[]}]}""");
        var result = await new LlmSplitter(fake, LlmRoute.SplitDefault, SplitFormat.Ids, new())
            .RunAsync([Group(1, 3), Group(2, 3), Group(3, 3)], TestContext.Current.CancellationToken);
        Assert.Equal(2, fake.Requests.Count);
        var retried = fake.Requests[1].User.Split('\n').Where(l => l.Contains('\t')).Select(l => l.Split('\t')[0]);
        Assert.Equal(["2", "3"], retried);
        Assert.Equal([1], result.Groups[0].Cuts);
        Assert.True(result.Groups[0].FirstPass);
        Assert.All(result.Groups, g => Assert.False(g.Dp));
        Assert.Equal(new int?[] { 98, 99 }, result.IgnoredGroupIds);
    }

    [Fact]
    public void PipeAlignmentUsesWholeRunesForThresholdAndCutAnchors()
    {
        string[] symbols = ["A", "B", "𠮷", "C", "D"];
        SplitGroup GroupOf(int count)
        {
            var tokens = symbols.Take(count).Select((s, i) => new Token(s, i * 100)).ToArray();
            return new(1, new(0, count), tokens, new WordBreaker());
        }
        Assert.False(PipeAlignment.TryMap(GroupOf(4), "AB|𠮶C", out _, out _, out bool lcs));
        Assert.True(lcs);
        Assert.False(PipeAlignment.TryMap(GroupOf(5), "AB|𠮶CD", out _, out _, out _));
        Assert.True(PipeAlignment.TryMap(GroupOf(5), "XB𠮷|CD", out var cuts, out _, out _));
        Assert.Equal([3], cuts);
    }

    [Fact]
    public void AmbiguousRepeatedSoundCannotAnchorPipeAndFidelityCountsOriginalRunes()
    {
        var tokens = "ああああいう".Select((c, i) => new Token(c.ToString(), i * 100)).ToArray();
        var g = new SplitGroup(1, new(0, tokens.Length), tokens, new WordBreaker());
        Assert.False(PipeAlignment.TryMap(g, "あ|ああいう", out _, out _, out bool lcs));
        Assert.True(lcs);
        Assert.Equal((2, 3), PipeAlignment.Fidelity("𠮷Ａ。", "𠮷|A。"));
    }

    [Fact]
    public async Task MissingGroupCanRecoverOnFeedbackWithoutTouchingValidAnswer()
    {
        int calls = 0;
        var fake = new Fake(_ => ++calls == 1 ? """{"groups":[{"id":1,"cuts":[1]}]}"""
            : """{"groups":[{"id":2,"cuts":[]}]}""");
        var result = await new LlmSplitter(fake, LlmRoute.SplitDefault, SplitFormat.Ids, new())
            .RunAsync([Group(1, 5), Group(2, 5)], TestContext.Current.CancellationToken);
        Assert.Equal([1], result.Groups[0].Cuts);
        Assert.True(result.Groups[0].FirstPass);
        Assert.False(result.Groups[1].FirstPass);
        Assert.False(result.Groups[1].Dp);
        Assert.Contains("缺失", fake.Requests[1].User);
    }

    [Fact, Trait("Category", "Live")]
    public async Task VertexCanSelectCutsOnSyntheticDialogue()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS"))) Assert.Skip("未设置 Vertex 凭据环境变量");
        if (Environment.GetEnvironmentVariable("V2S_LIVE") != "1") Assert.Skip("需要显式启用付费测试");
        var settings = new AppSettings();
        var result = await new LlmSplitter(new LlmRouter(settings), settings.Split, SplitFormat.Ids, settings.Anime)
            .RunAsync([Group(1, 4)], TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(result.Groups).Dp);
    }
}
