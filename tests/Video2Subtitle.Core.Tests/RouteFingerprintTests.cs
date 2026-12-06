using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class RouteFingerprintTests
{
    [Theory]
    [InlineData("vertex:model:MEDIUM", "9492dd9c0e9cc1282394ed7ea26ff5cf0dab31dfecc64fae5ecf2263d5d12bd1",
        "bd459277c6696c541179bbfb95cc73c2581b58efe817dcd4a262282a85dd7ac9", "3ffc9437fd50c4eaddf9c4f9647f12e0269adddf959843a8217a6d2468b6df77")]
    [InlineData("openrouter:org/model#low","1731dfc998815f3a7696a57e39b958b8623e90436686a2de914ecca551c0ef09",
        "7782232f6b5cff64e51c5e0f21285695686a1a661a9d602fae18c19b656c290c", "d409d7485fad42edb5156aae21c88ff25293d4b01f8084ed4ba09558453bcdfe")]
    [InlineData("aistudio:model:HIGH:flex", "143a59667e361cb47710bff9592dfed5713ea1bcb9330faa32c6183be9052fa1",
        "966e9fc10e91db3a2b7cf6e8cf4b33aaed3d70b792bc9947ccba89bf89f8d6f9", "8900fe2ee965613f56191375a07ea19a7a1061bddda94d00177cb556bd05a017")]
    public void ExistingStageFingerprintsStayByteIdentical(string text, string split, string analysis, string translation)
    {
        var route = LlmRoute.Parse(text);
        var splitInputs = ProjectSegmentation.Inputs([], new(0, 32, [], []), new(), "prompt", route, SplitFormat.Ids, [], new());
        var a = TranslationText.Hash(new AnalysisInputs("script", route, "prompt", 100, 2), TranslationJson.Default.AnalysisInputs);
        var t = TranslationText.Hash(ProjectTranslation.Inputs([], route, "prompt", new(), true), TranslationJson.Default.TranslationInputs);
        Assert.Equal((split, analysis, translation), (ProjectSegmentation.InputHash(splitInputs), a, t));
    }
}
