using System.Net.Http.Headers;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LlmRetryTests
{
    [Fact]
    public void AiStudioBackoffFitsExponentialWindowsAndHonorsWaitBudget()
    {
        var plan = new LlmRetryPlan(LlmProvider.AiStudio, new(), studio: new() { MaxAttempts = 6, RetryWaitBudgetSeconds = 10 });
        Assert.InRange(plan.Next(503)!.Value.TotalSeconds, 0, 2);
        Assert.InRange(plan.Next(429, """{"error":{"details":[{"@type":42},{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"bad"}]}}""")!.Value.TotalSeconds, 0, 4);
        Assert.Null(plan.Next(503, retryAfter: new(TimeSpan.FromSeconds(11))));
        Assert.Null(plan.PreferredLocation);
        Assert.False(plan.SwitchedAfterQuota);
    }

    [Fact]
    public void ExponentialFullJitterCapsAtSixtySeconds()
    {
        double[] windows = [2, 4, 8, 16, 32, 60, 60, 60];
        for (int i = 0; i < windows.Length; i++)
        {
            Assert.Equal(TimeSpan.Zero, LlmRetryPlan.FullJitter(i + 1, 0));
            Assert.Equal(windows[i] / 2, LlmRetryPlan.FullJitter(i + 1, .5).TotalSeconds);
            Assert.Equal(windows[i] * 1000 - 1, LlmRetryPlan.FullJitter(i + 1, .999999).TotalMilliseconds);
        }
    }

    [Fact]
    public void RetryAfterTakesPrecedenceAndBudgetIsSharedAcrossLocations()
    {
        var plan = new LlmRetryPlan(LlmProvider.Vertex, new() { RetryWaitBudgetSeconds = 90,
            FallbackLocations = ["us", "eu"] });
        var minute = new RetryConditionHeaderValue(TimeSpan.FromSeconds(70));
        Assert.Equal(TimeSpan.FromSeconds(70), plan.Next(429, retryAfter: minute));
        Assert.Equal(TimeSpan.Zero, plan.Next(429, retryAfter: minute));
        Assert.Equal("us", plan.Location);
        Assert.Equal(TimeSpan.FromSeconds(20), plan.Next(429, retryAfter: new(TimeSpan.FromSeconds(20))));
        Assert.Equal(TimeSpan.Zero, plan.Next(429));
        Assert.Equal("eu", plan.Location);
        Assert.Null(plan.Next(429));
        Assert.Equal(TimeSpan.FromSeconds(90), plan.TotalWait);
    }

    [Fact]
    public void DefaultQuotaLimitIsEightAndTransientFailuresUseThreeAttempts()
    {
        var plan = new LlmRetryPlan(LlmProvider.Vertex, new() { FallbackLocations = [] });
        for (int i = 1; i < 8; i++)
            Assert.Equal(TimeSpan.Zero, plan.Next(429, retryAfter: new(TimeSpan.Zero)));
        Assert.Null(plan.Next(429));
        plan = new LlmRetryPlan(LlmProvider.Vertex, new() { FallbackLocations = [] });
        Assert.NotNull(plan.Next(504));
        Assert.NotNull(plan.Next(503));
        Assert.Null(plan.Next(500));
    }

    [Fact]
    public void MixedStatusesCannotExceedTheConfiguredQuotaAttemptLimit()
    {
        var plan = new LlmRetryPlan(LlmProvider.Vertex, new() { FallbackLocations = ["eu"], RateLimitMaxAttempts = 3 });
        Assert.NotNull(plan.Next(504));
        Assert.Equal(TimeSpan.Zero, plan.Next(429, retryAfter: new(TimeSpan.Zero)));
        Assert.Equal(TimeSpan.Zero, plan.Next(429));
        Assert.Equal("eu", plan.Location);
    }
}
