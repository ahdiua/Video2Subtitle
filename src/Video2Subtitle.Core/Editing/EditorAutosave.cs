namespace Video2Subtitle.Core.Editing;

// 调用方在同一同步上下文编辑；快照写入期间的新输入由下一次循环接续。
public sealed class EditorAutosave(Func<CancellationToken, Task> write, TimeSpan? delay = null)
{
    private readonly SemaphoreSlim writer = new(1);
    private CancellationTokenSource? debounce;
    private long revision, saved;
    public bool Pending => saved != revision;
    private string? conflict;
    public bool Conflicted => conflict != null;
    public event Action<Exception>? Failed;

    public void Changed()
    {
        revision++;
        debounce?.Cancel();
        if (Conflicted) return;
        debounce = new();
        _ = LaterAsync(debounce);
    }

    private async Task LaterAsync(CancellationTokenSource timer)
    {
        try
        {
            await Task.Delay(delay ?? TimeSpan.FromSeconds(1), timer.Token);
            await FlushAsync(CancellationToken.None);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
        catch (Exception ex) { Failed?.Invoke(ex); }
        finally
        {
            if (ReferenceEquals(timer, debounce)) debounce = null;
            timer.Dispose();
        }
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        debounce?.Cancel();
        await writer.WaitAsync(ct);
        try
        {
            if (conflict != null) throw new EditorConflictException(conflict);
            while (Pending)
            {
                long target = revision;
                await write(ct);
                saved = target;
            }
        }
        catch (EditorConflictException ex) { conflict = ex.Message; throw; }
        finally { writer.Release(); }
    }
}
