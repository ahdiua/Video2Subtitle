namespace Video2Subtitle.Core.Players;

public static class PreviewShutdown
{
    // 先停止本次启动的外部会话，再等待编辑器操作锁和各宿主的清理。
    public static async Task<bool> CloseWindowAsync(MpvController? ownedExternal, Func<Task> closePlayers, TimeSpan limit)
    {
        if (ownedExternal == null) return await VideoSurfaceLifetime.WaitForExitAsync(closePlayers(), limit);

        var stop = ownedExternal.RequestStop();
        var finished = Task.WhenAll(stop, closePlayers());
        var confirm = TimeSpan.FromMilliseconds(Math.Min(500, limit.TotalMilliseconds / 2));
        if (await VideoSurfaceLifetime.WaitForExitAsync(finished, limit - confirm)) return true;

        // 在走进程级退出分支前，同步触发该会话 ProcessRunner 的杀树回调，再留出退出确认时间。
        ownedExternal.TerminateProcessTree();
        return await VideoSurfaceLifetime.WaitForExitAsync(finished, confirm);
    }
}
