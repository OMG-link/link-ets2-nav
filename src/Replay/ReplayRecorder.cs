using LinkEts2Nav.Shared;

namespace LinkEts2Nav.Replay;

public interface IReplayAppender
{
    void AppendData(string module, ReadOnlySpan<byte> data);
}

public interface IReplayExporter
{
    void SaveReplay(string directory, string? comment);
}

public sealed class ReplayRecorder : IReplayAppender, IReplayExporter
{
    internal const int ReplayCapacity = 100_000_000;
    internal const string ReplayFileName = "replay.log";
    internal const string CommentFileName = "comment.txt";

    private const string NoReplay = "当前会话没有可保存的回放。";

    private readonly object lifetime = new();
    private readonly object fileLock = new();
    private readonly StorageWarning warning = new("回放");
    private readonly LiveRecording? live;
    private int active;
    private bool saving;
    private bool stopping;
    private bool closed;

    public static ReplayRecorder Start(string directory, Guid sessionId, Func<long> currentFrame) =>
        new(directory, sessionId, currentFrame, ReplayCapacity, null);

    public static ReplayRecorder StartReplay() => new();

    private ReplayRecorder() { }

    private sealed record LiveRecording(ReplaySegments Segments, Func<long> CurrentFrame);

    internal ReplayRecorder(string directory, Guid sessionId, Func<long> currentFrame,
        int budget, Func<string, Stream>? create)
    {
        live = new(new ReplaySegments(directory, sessionId, budget, create), currentFrame);
    }

    public void SaveKeyframe(IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)> states)
    {
        Admit();
        try
        {
            if (live is { } recording)
                Write(recording, new ReplayRecord(states));
        }
        finally { Release(); }
    }

    public void AppendData(string module, ReadOnlySpan<byte> data)
    {
        Admit();
        try
        {
            if (live is { } recording)
                Write(recording, new ReplayRecord(module, data));
        }
        finally { Release(); }
    }

    public void AppendPluginRestart()
    {
        Admit();
        try
        {
            if (live is { } recording)
                Write(recording, ReplayRecord.PluginRestart());
        }
        finally { Release(); }
    }

    private void Write(LiveRecording recording, ReplayRecord record)
    {
        var frame = recording.CurrentFrame();
        lock (fileLock)
            recording.Segments.Write(frame, record);
    }

    public void SaveReplay(string directory, string? comment)
    {
        Admit(save: true);
        try
        {
            if (live is not { } recording)
                throw new ReplaySaveException(NoReplay);

            if (comment?.Length > 4000)
                throw new ReplaySaveException("回放备注最多可输入 4,000 个字符。");

            lock (fileLock)
                Export(recording.Segments, directory, comment);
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

    private void Export(ReplaySegments segments, string directory, string? comment)
    {
        if (!segments.HasRecords)
            throw new ReplaySaveException(NoReplay);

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
            live?.Segments.Close();
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;
}
