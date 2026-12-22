namespace LinkEts2Nav.Shared;

// Each file owner reports its first failure directly, even when the log itself is unavailable.
internal sealed class StorageWarning(string owner)
{
    private int reported;

    internal void Report(string detail)
    {
        if (Interlocked.Exchange(ref reported, 1) != 0) return;
        try { Console.Error.WriteLine($"{owner}文件操作失败，导航继续运行。本轮仅提示一次。{detail}"); }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // Standard error may have been closed independently of this session.
        }
    }
}
