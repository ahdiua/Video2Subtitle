using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LlmCostBudgetTests
{
    [Theory]
    [InlineData(LlmPurpose.Split, "MINIMAL", 8192, 1024)]
    [InlineData(LlmPurpose.Analyze, "MEDIUM", 32768, 12288)]
    [InlineData(LlmPurpose.Translate, "HIGH", 32768, 8192)]
    [InlineData(LlmPurpose.Translate, "XHIGH", 1000, 1000)]
    [InlineData(LlmPurpose.Judge, "MEDIUM", 2048, 2048)]
    public void ReservationUsesPurposeThinkingAndOutputCeiling(LlmPurpose purpose, string level, int ceiling, int expected)
    {
        var request = new LlmRequest(new(LlmProvider.Vertex, "test", level), "", "", ceiling, purpose);
        Assert.Equal(expected, LlmHttpClient.ExpectedOutputTokens(request));
    }

    [Fact]
    public async Task ConcurrentReservationsSettleBeforeAnotherAttemptCanStart()
    {
        var ct = TestContext.Current.CancellationToken;
        var budget = new LlmCostBudget(.8m);
        await budget.ReserveAsync(.6m, ct);
        var waiting = budget.ReserveAsync(.6m, ct);
        Assert.False(waiting.IsCompleted);
        budget.Settle(.6m, .2m);
        await waiting.WaitAsync(ct);
        budget.Settle(.6m, null);
        await Assert.ThrowsAsync<LlmBudgetException>(() => budget.ReserveAsync(.01m, ct));
    }

    [Fact]
    public async Task BatchLedgerIncludesOnlyNewCloudRowsAndKeepsUnknowns()
    {
        var ct = TestContext.Current.CancellationToken;
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(path, [
                """{"mode":"batch","correlationId":"old/batch/a","cost":9}""",
                """{"correlationId":"run/batch/analyze/1","cost":0.1}""",
                """{"mode":"batch","correlationId":"run/batch/a","cost":0.25}""",
                """{"mode":"batch","correlationId":"run/batch/b","httpStatus":200,"cost":null}"""
            ], ct);
            var (known, unknown) = await LlmCostBudget.ReadCostsAsync(path, "run/batch", true, ct);
            var budget = new LlmCostBudget(.5m);
            budget.Settle(0, .1m);
            budget.RecordBatchCosts(known, unknown);
            Assert.Equal((.35m, 1), (budget.KnownCost, budget.UnknownRows));
            await Assert.ThrowsAsync<LlmBudgetException>(() => budget.ReserveAsync(.16m, ct));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SumIncludesPartialFailuresAndRetriesOnlyForSelectedCombination()
    {
        var ct = TestContext.Current.CancellationToken;
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(path, [
                """{"correlationId":"ab0/a","httpStatus":200,"cost":9}""",
                """{"correlationId":"ab/a","httpStatus":429,"cost":null}""",
                """{"correlationId":"ab/a","httpStatus":200,"cost":0.08}""",
                """{"correlationId":"ab/a","httpStatus":200,"cost":0.02}""",
                """{"correlationId":"ab/b","httpStatus":200,"cost":0.04}"""
            ], ct);
            Assert.Equal(.14m, await LlmCostBudget.ReadCostAsync(path, "ab", ct));
            await File.AppendAllTextAsync(path, """{"correlationId":"ab/c","httpStatus":200,"cost":null}""", ct);
            Assert.Null(await LlmCostBudget.ReadCostAsync(path, "ab", ct));
        }
        finally { File.Delete(path); }
    }
}
