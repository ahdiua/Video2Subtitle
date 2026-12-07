using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class TranslatorTests
{
    private static Cue[] Cues(int count) => Enumerable.Range(1, count).Select(i => new Cue { Id = i,
        Source = $"原文{i}", StartMs = i * 1000, EndMs = i * 1000 + 500 }).ToArray();

    private static async Task<TranslationBatchResult[]> Run(LlmSplitterTests.Fake fake, Cue[] cues) =>
        (await new Translator(fake, LlmRoute.AnalysisDefault, "测试", new(), true, null).TranslateSegmentAsync(cues,
            0, cues.Length, null, false, "test", TestContext.Current.CancellationToken)).Batches;

    private static BatchInput Input(LlmRequest r) => JsonSerializer.Deserialize(r.User, TranslationText.Json.BatchInput)!;

    // .gitattributes 让新检出（CI、发布构建）的提示词变成 CRLF；读入后必须与 LF 工作区一致，否则分析、翻译、断句指纹会漂移。
    [Fact]
    public void EmbeddedPromptsUseLfRegardlessOfCheckout()
    {
        foreach (string name in new[] { "analyze", "anime", "lecture" })
            Assert.DoesNotContain("\r", TranslationText.Prompt(name));
        foreach (var format in Enum.GetValues<Video2Subtitle.Core.Segmentation.SplitFormat>())
            Assert.DoesNotContain("\r", Video2Subtitle.Core.Segmentation.LlmSplitter.LoadPrompt(format));
    }

    [Fact]
    public async Task PartialErrorsRetryOnlyInvalidIdsTwiceThenRepairOneAtATime()
    {
        var cues = Cues(5);
        int calls = 0;
        var fake = new LlmSplitterTests.Fake(r => ++calls switch
        {
            1 => """{"items":[{"id":1,"zh":"先答"},{"id":2,"zh":"甲"},{"id":2,"zh":"乙"},{"id":3,"zh":" "},{"id":4,"zh":"。"},{"id":99,"zh":"多余"}]}""",
            2 => throw new LlmFormatException("""{"items":[{"id":2,"zh":"能保留"},{"id":3,"src_fix":4}]}"""),
            3 => throw new LlmTruncatedException(),
            4 => """{"items":[{"id":3,"zh":"好，走。","src_fix":"原文三"}]}""",
            5 => """{"items":[{"id":4,"zh":"四"}]}""",
            _ => """{"items":[{"id":99,"zh":"无关"}]}"""
        });
        var batch = Assert.Single(await Run(fake, cues));
        Assert.False(batch.FirstPassValid);
        var inputs = fake.Requests.Select(Input).ToArray();
        Assert.Equal(6, inputs.Length);
        Assert.Equal([2, 3, 4, 5], inputs[1].Items.Select(i => i.Id));
        Assert.Contains("重复", inputs[1].Feedback);
        Assert.Equal([3, 4, 5], inputs[2].Items.Select(i => i.Id));
        Assert.All(inputs.Skip(3), input => Assert.Single(input.Items));
        Assert.Equal(["先答", "能保留", "好 走", "四", "原文5"], cues.Select(c => c.Translation));
        Assert.Equal("原文三", cues[2].SourceFix);
        Assert.Equal([3, 5], cues.Where(c => c.Flags.HasFlag(CueFlags.NeedsReview)).Select(c => c.Id));
    }

    [Fact]
    public async Task InvalidCorrectionsKeepTranslationsAndCountOnlyDiscardedFixes()
    {
        var cues = Cues(6);
        cues[0].Source = "Ａ　Ｂ";
        string?[] fixes = ["A B", "/><script>alert(1)</script>", "完全無関係", null, "原文五", "別の文章"];
        var fake = new LlmSplitterTests.Fake(_ => JsonSerializer.Serialize(new TranslationAnswer(
            cues.Select((c, i) => new TranslationItem(c.Id, i == 5 ? "普lei阿得斯" : "正常", fixes[i])).ToArray()),
            TranslationText.Json.TranslationAnswer));
        var batch = Assert.Single(await Run(fake, cues));
        Assert.Equal(4, batch.DiscardedSourceFixes);
        Assert.All(cues[..4], c =>
        {
            Assert.Equal("正常", c.Translation);
            Assert.Null(c.SourceFix);
            Assert.False(c.Flags.HasFlag(CueFlags.NeedsReview));
        });
        Assert.Equal("原文五", cues[4].SourceFix);
        Assert.Null(cues[5].SourceFix);
        Assert.True(cues[5].Flags.HasFlag(CueFlags.NeedsReview));
    }

    [Theory]
    [InlineData("クルシさん", "クルシュさん", true)]
    [InlineData("夏樹君", "ナツキ君", true)]
    [InlineData("霊夢。", "レム。", true)]
    [InlineData("コジャスタイガー", "ゴージャスタイガー", true)]
    [InlineData("なるべ**んな", "なるべくそんな", true)]
    [InlineData("𠀀𠀁", "𠀂𠀃", false)]
    [InlineData("前／予定", "前/予報", true)]
    [InlineData("前後", "前／後", false)]
    [InlineData("今日は。", "昼ご飯。", false)]
    [InlineData("時計。", "バナナ。", false)]
    public void SourceFixSimilarityUsesRunesAndAdmitsShortJapaneseNames(string original, string fix, bool valid) =>
        Assert.Equal(valid, SourceFixValidator.IsPlausible(original, fix));

    [Theory]
    [InlineData("普lei阿得斯", true)]
    [InlineData("普léi阿得斯", true)]
    [InlineData("他叫葛렉", true)]
    [InlineData("汉字ᄀ", true)]
    [InlineData("这里是OpenAI开发的，来自Apple公司", false)]
    [InlineData("使用RTX4090型和WiFi设备", false)]
    [InlineData("耗电3mW，带宽50MHz，长度用mm表示", false)]
    [InlineData("请J.R.和JP确认，程序用python编写", false)]
    [InlineData("翻译成Lei后再读 lei", false)]
    public void ChineseWarningsAvoidNamesModelsUnitsAndInitials(string text, bool warning) =>
        Assert.Equal(warning, ChineseTextReview.Suspicious(text));

    [Fact]
    public void LatinNameCopiedFromOriginalIsExemptButHangulStillWarns()
    {
        Assert.False(ChineseTextReview.Suspicious("请lei先生入座", "Please ask Lei to sit down."));
        Assert.True(ChineseTextReview.Suspicious("请렉先生入座", "렉"));
    }

    [Fact]
    public async Task ExtraIdDoesNotDiscardValidTranslations()
    {
        var fake = new LlmSplitterTests.Fake(_ => """{"items":[{"id":2,"zh":"二"},{"id":99,"zh":"多余"},{"id":1,"zh":"一"}]}""");
        var cues = Cues(2);
        Assert.False(Assert.Single(await Run(fake, cues)).FirstPassValid);
        Assert.Single(fake.Requests);
        Assert.Equal(["一", "二"], cues.Select(c => c.Translation));
    }

    [Fact]
    public async Task BlockOnRetryMarksOnlyUnfinishedItemsAndNextBatchContinues()
    {
        int calls = 0;
        var fake = new LlmSplitterTests.Fake(_ => ++calls switch
        {
            1 => """{"items":[{"id":12,"zh":"已译"}]}""",
            2 => throw new LlmBlockedException("SAFETY"),
            _ => """{"items":[{"id":26,"zh":"继续"}]}"""
        });
        var cues = Cues(26);
        var batches = await Run(fake, cues);
        Assert.Equal(2, batches.Length);
        Assert.Equal("继续", cues[^1].Translation);
        Assert.Equal("已译", cues[11].Translation);
        Assert.All(cues.Where(c => c.Id != 12 && c.Id != 26), c =>
        {
            Assert.True(c.Flags.HasFlag(CueFlags.NeedsReview));
            Assert.Equal(c.Source, c.Translation);
        });
        Assert.False(cues[11].Flags.HasFlag(CueFlags.NeedsReview));
        Assert.False(cues[^1].Flags.HasFlag(CueFlags.NeedsReview));
    }

    [Theory]
    [InlineData("先走，稍后。还有？！…", true, "先走 稍后 还有？！…")]
    [InlineData(" 先走 。 还有。 ", true, "先走 还有")]
    [InlineData("先走，还有。", false, "先走，还有。")]
    public void ChinesePunctuationIsOptional(string raw, bool normalize, string expected) =>
        Assert.Equal(expected, Translator.Format(raw, normalize));

    [Theory]
    [InlineData("把「，」改成「。」", "把「，」改成「。」")]
    [InlineData("读『甲，「乙。」』，再读。", "读『甲，「乙。」』 再读")]
    [InlineData("用\"，\"，或用\"。\"。", "用\"，\" 或用\"。\"")]
    public void PreservesQuotedPunctuation(string raw, string expected) => Assert.Equal(expected, Translator.Format(raw, true));

    [Fact]
    public async Task SingleRepairRebuildsItsOwnWindowAndFeedback()
    {
        var cues = Cues(31);
        // 段从 id 3 开始；第 1 批末尾是 id 27。
        var fake = new LlmSplitterTests.Fake(r =>
        {
            var input = Input(r);
            var items = input.Items.Where(i => input.Items.Length == 1 || i.Id is not (5 or 26))
                .Select(i => new TranslationItem(i.Id, $"新译{i.Id}")).ToArray();
            return JsonSerializer.Serialize(new TranslationAnswer(items), TranslationText.Json.TranslationAnswer);
        });
        await new Translator(fake, LlmRoute.AnalysisDefault, "测试", new(), true, null)
            .TranslateSegmentAsync(cues, 2, 29, null, false, "test", TestContext.Current.CancellationToken);
        var repairs = fake.Requests.Select(Input).Where(i => i.Items.Length == 1).ToArray();
        Assert.Equal([5, 26], repairs.Select(i => i.Items[0].Id));
        Assert.Equal([3, 4], repairs[0].Previous.Select(l => l.Id));
        Assert.Equal([6, 7, 8, 9], repairs[0].Following.Select(l => l.Id));
        Assert.Equal(Enumerable.Range(20, 6), repairs[1].Previous.Select(l => l.Id));
        Assert.Equal([27, 28, 29], repairs[1].Following.Select(l => l.Id));
        foreach (var repair in repairs)
        {
            Assert.All(repair.Previous, l => Assert.Equal($"新译{l.Id}", l.Zh));
            Assert.Empty(repair.Edited);
            Assert.Equal($"请单独补译 id {repair.Items[0].Id}，返回一条有效译文。", repair.Feedback);
        }
    }

    [Fact]
    public void RecalculatesLengthAndSpeedAtExactBoundsAndRetainsOtherFlags()
    {
        var cue = Cues(1)[0];
        cue.Flags = CueFlags.TooShort | CueFlags.Edited | CueFlags.TooLong | CueFlags.TooFast;
        cue.Translation = "字𠀀";
        var options = new SegmentationOptions { TranslationLimit = 2, CpsWarningThreshold = 4 };
        Translator.UpdateFlags(cue, options);
        Assert.Equal(CueFlags.TooShort | CueFlags.Edited, cue.Flags);
        cue.Translation += "字";
        cue.SourceFix = "原稿";
        Translator.UpdateFlags(cue, options);
        Assert.Equal(CueFlags.TooShort | CueFlags.Edited | CueFlags.TooLong | CueFlags.TooFast | CueFlags.NeedsReview, cue.Flags);
    }
}
