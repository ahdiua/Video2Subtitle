namespace Video2Subtitle.Core.Serialization;

// 跨进程独占锁文件，以及“文件被其他句柄占用”的跨平台判断。
internal static class FileLock
{
    // Windows：共享冲突 32、锁冲突 33。Unix：.NET 用 flock 模拟 FileShare，冲突时为 EWOULDBLOCK（Linux 11，macOS/BSD 35）。
    internal static bool IsContention(IOException ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xffff) is 32 or 33
        : ex.HResult == (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11);

    // Windows 关闭时删除锁文件。Unix 上保留：.NET 关闭时先删除再释放 flock，晚到的打开者可能锁住已删除的旧文件，
    // 同时另一个人新建同名文件也拿到锁，两边都以为自己持锁。
    internal static FileStream Open(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
        OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None);

    // 被占用时短暂等待后重试，最多约 attempts 次。
    internal static async Task<FileStream> WaitAsync(Func<FileStream> open, int attempts, CancellationToken ct = default)
    {
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { return open(); }
            catch (IOException ex) when (IsContention(ex) && i < attempts)
            {
                await Task.Delay(Random.Shared.Next(5, 25), ct);
            }
        }
    }
}
