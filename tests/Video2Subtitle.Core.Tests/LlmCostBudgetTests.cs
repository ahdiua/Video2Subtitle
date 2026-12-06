using Video2Subtitle.Core.Llm;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LlmCostBudgetTests
{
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
