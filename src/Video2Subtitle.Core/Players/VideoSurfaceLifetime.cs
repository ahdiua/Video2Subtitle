namespace Video2Subtitle.Core.Players;

// 宿主线程串行调用。await 保留其同步上下文，保证 HWND 在创建它的线程销毁。
public sealed class VideoSurfaceLifetime(Func<nint> create, Action<nint> destroy)
{
    private readonly List<Task> retired = [];
    public static TimeSpan ShutdownTimeout { get; } = TimeSpan.FromSeconds(3);
    public nint Current { get; private set; }
    public nint Acquire()
    {
        if (Current == 0) Current = create();
        return Current;
    }

    public static async Task<bool> WaitForExitAsync(Task exit, TimeSpan limit)
    {
        if (!exit.IsCompleted && await Task.WhenAny(exit, Task.Delay(limit)) != exit) return false;
        await exit;
        return true;
    }

    public async Task<bool> ReleaseAsync(nint wid, Task exit, TimeSpan limit)
    {
        if (wid == 0 || wid != Current) throw new InvalidOperationException(Messages.PlayerHostMismatch);
        if (await WaitForExitAsync(exit, limit)) return true;
        Current = 0;
        var release = DestroyAfterExitAsync(wid, exit);
        lock (retired)
        {
            retired.RemoveAll(task => task.IsCompletedSuccessfully);
            retired.Add(release);
        }
        return false;
    }

    private async Task DestroyAfterExitAsync(nint wid, Task exit)
    {
        try { await exit; }
        finally { destroy(wid); }
    }

    public async Task WaitForRetiredAsync()
    {
        Task[] snapshot;
        lock (retired) snapshot = retired.ToArray();
        try { await Task.WhenAll(snapshot); }
        finally
        {
            lock (retired)
            {
                foreach (var task in snapshot) retired.Remove(task);
            }
        }
    }

    public void DisposeCurrent()
    {
        if (Current == 0) return;
        destroy(Current);
        Current = 0;
    }
}
