using LinkEts2Nav.Shared;

namespace LinkEts2Nav.Replay;

public sealed class ReplayRecorder
{
    internal const int ReplayCapacity = 100_000_000;
    internal const string ReplayFileName = "replay.log";
    internal const string CommentFileName = "comment.txt";

    private readonly object lifetime = new();
    private readonly object fileLock = new();
    private readonly StorageWarning warning = new("回放");
    private readonly Func<long> currentFrame;
    private readonly ReplaySegments? segments;
    private int active;
    private bool saving;
    private bool stopping;
    private bool closed;

    public static ReplayRecorder Start(string directory, Guid sessionId, Func<long> currentFrame) =>
        new(directory, sessionId, currentFrame, ReplayCapacity, null);

    internal ReplayRecorder(string directory, Guid sessionId, Func<long> currentFrame,
        int budget, Func<string, Stream>? create)
    {
        this.currentFrame = currentFrame;
        try { segments = new ReplaySegments(directory, sessionId, budget, create); }
        catch (Exception error) when (IsFileError(error))
        {
            warning.Report($"本轮回放无法录制。{error.Message}");
        }
    }

    public bool SaveKeyframe(IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)> states) =>
        Write(new ReplayRecord(states));

    public bool AppendData(string module, ReadOnlySpan<byte> data) =>
        Write(new ReplayRecord(module, data));

    private bool Write(ReplayRecord record)
    {
        Admit();
        try
        {
            var frame = currentFrame();
            lock (fileLock)
                return segments?.Write(frame, record) ?? false;
        }
        catch (Exception error) when (IsFileError(error))
        {
            warning.Report($"回放漏记。{error.Message}");
            return false;
        }
        finally { Release(); }
    }

    public void SaveReplay(string directory, string? comment)
    {
        Admit(save: true);
        try
        {
            if (comment?.Length > 4000)
                throw new ReplaySaveException("回放备注最多可输入 4,000 个字符。");

            lock (fileLock)
                Export(directory, comment);
        }
        catch (Exception error) when (IsFileError(error))
        {
            throw new ReplaySaveException("保存回放失败。", error);
        }
        finally
        {
            Release(save: true);
        }
    }

    private void Export(string directory, string? comment)
    {
        if (segments is null || !segments.HasRecords)
            throw new ReplaySaveException("当前会话没有可保存的回放。");

        string target;
        try
        {
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new ReplaySaveException("回放保存路径无效。", error);
        }

        if (Path.Exists(target))
            throw new ReplaySaveException("回放保存路径已存在。");

        var parent = Path.GetDirectoryName(target)
            ?? throw new ReplaySaveException("回放保存路径无效。");
        var temporary = Path.Combine(parent, $".replay-{Guid.NewGuid():N}");
        var replayPath = Path.Combine(temporary, ReplayFileName);
        var commentPath = Path.Combine(temporary, CommentFileName);
        var created = false;
        try
        {
            if (!Directory.Exists(parent))
                throw new DirectoryNotFoundException("回放副本的上级目录不存在。");

            Directory.CreateDirectory(temporary);
            created = true;
            using (var destination = new FileStream(replayPath, FileMode.CreateNew, FileAccess.Write))
                segments.CopyTo(destination);
            if (comment is not null)
                File.WriteAllText(commentPath, comment);
            try
            {
                Directory.Move(temporary, target);
            }
            catch (IOException error) when (Path.Exists(target))
            {
                throw new ReplaySaveException("回放保存路径已存在。", error);
            }

            created = false;
        }
        finally
        {
            if (created)
            {
                try
                {
                    File.Delete(replayPath);
                    File.Delete(commentPath);
                    Directory.Delete(temporary);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    warning.Report(error.Message);
                }
            }
        }
    }

    // Reserve the save slot before waiting for the file lock. Stop drains all admitted operations.
    private void Admit(bool save = false)
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            if (save && saving)
                throw new ReplaySaveException("已有回放正在保存。");
            if (save) saving = true;
            active++;
        }
    }

    private void Release(bool save = false)
    {
        lock (lifetime)
        {
            if (save) saving = false;
            if (--active == 0 && stopping) Monitor.PulseAll(lifetime);
        }
    }

    public void Stop()
    {
        lock (lifetime)
        {
            stopping = true;
            while (active != 0) Monitor.Wait(lifetime);
            if (closed) return;
            closed = true;
            try { segments?.Close(); }
            catch (Exception error) when (IsFileError(error)) { warning.Report(error.Message); }
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;
}
