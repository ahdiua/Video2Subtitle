using System.Text.Json;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

// 文件锁和并发追加在 Windows、Linux、macOS 上的行为要一致（命令行三个平台都发布）。
public sealed class CrossPlatformTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-xplat-");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => directory.Delete(true);

    [Fact]
    public async Task ConcurrentLogAppendsKeepEveryLineIntact()
    {
        // Unix 上 FileMode.Append 只在打开时定位到末尾，FileShare 也不互斥；不加锁时并发写会互相覆盖。
        var paths = new ProjectPaths(directory.FullName);
        const int Writers = 48;
        await Task.WhenAll(Enumerable.Range(0, Writers).Select(i => Task.Run(async () =>
        {
            var log = new LlmCallLog(false, paths);
            var attempt = new LlmAttempt(DateTimeOffset.UtcNow, "translate", "vertex", "test", null, null,
                $"run/translate/{i}", 1, 200, 0, new(100, 10, 1, 0), .001m, "STOP", LlmCallLog.Completed,
                new string('x', 2000 + i), null, "global", 0, null);
            await log.AppendAsync(attempt, "", null, HttpRedactor.Empty);
        }, Ct)));
        string[] lines = await File.ReadAllLinesAsync(paths.Llm, Ct);
        Assert.Equal(Writers, lines.Length);
        var ids = lines.Select(line => JsonDocument.Parse(line).RootElement.GetProperty("correlationId").GetString()).ToHashSet();
        Assert.Equal(Writers, ids.Count);
    }

    [Fact]
    public void SecondLockHolderIsReportedAsProjectBusy()
    {
        var paths = new ProjectPaths(directory.FullName);
        using (ProjectStore.Lock(paths))
        {
            var busy = Assert.Throws<IOException>(() => ProjectStore.Lock(paths));
            Assert.Equal(PipelineFailure.ProjectBusy, PipelineErrors.Classify(busy));
            var raw = Assert.Throws<IOException>(() => FileLock.Open(Path.Combine(directory.FullName, ".project.lock")));
            Assert.True(FileLock.IsContention(raw));
        }
        // 释放后能再次拿到锁。
        using (ProjectStore.Lock(paths)) { }
    }

    [Fact]
    public async Task WaitingLockAcquiresAfterRelease()
    {
        var paths = new ProjectPaths(directory.FullName);
        var held = ProjectStore.Lock(paths);
        var waiting = ProjectStore.LockAsync(paths, Ct);
        await Task.Delay(120, Ct);
        Assert.False(waiting.IsCompleted);
        held.Dispose();
        using var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task HandWrittenSettingsFromCliDocsLoadAsWritten()
    {
        // docs/cli.md「在 Linux 和 macOS 上」的示例：没有设置界面时手写，其他项取默认值。
        string path = Path.Combine(directory.FullName, "settings.json");
        await File.WriteAllTextAsync(path, """
            {
              "translate": { "provider": "OpenRouter", "model": "google/gemini-4-argon", "thinkingLevel": "HIGH" },
              "analyze": { "provider": "OpenRouter", "model": "google/gemini-4-argon", "thinkingLevel": "HIGH" },
              "split": { "provider": "OpenRouter", "model": "google/gemini-3.5-flash-lite", "thinkingLevel": "MINIMAL" }
            }
            """, Ct);
        var settings = await new SettingsStore(path).LoadAsync(Ct);
        var defaults = new AppSettings();
        Assert.Equal(new LlmRoute(LlmProvider.OpenRouter, "google/gemini-4-argon", "HIGH"), settings.Translate);
        Assert.Equal(settings.Translate, settings.Analyze);
        Assert.Equal(new LlmRoute(LlmProvider.OpenRouter, "google/gemini-3.5-flash-lite", "MINIMAL"), settings.Split);
        Assert.Equal("env:OR_API", settings.OpenRouterKeyRef.Reference);
        Assert.Equal(defaults.Proxy, settings.Proxy);
        Assert.Equal(defaults.Stt, settings.Stt);
        Assert.True(Path.IsPathFullyQualified(settings.ProjectsRoot));
    }

    [Fact]
    public void MissingFileIsNotContention()
    {
        var error = Assert.ThrowsAny<IOException>(() =>
            new FileStream(Path.Combine(directory.FullName, "missing", "x"), FileMode.Open));
        Assert.False(FileLock.IsContention(error));
    }
}
