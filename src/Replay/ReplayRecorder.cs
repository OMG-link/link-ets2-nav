using System.Text.Json;
using LinkEts2Nav.Shared;

namespace LinkEts2Nav.Replay;

internal sealed class ReplayRecorder
{
    internal const int ReplayCapacity = 100_000_000;
    internal const string RingFileName = "replay.ring";
    internal const string ReplayFileName = "replay.log";
    internal const string CommentFileName = "comment.txt";

    private readonly object lifetime = new();
    private readonly object fileLock = new();
    private readonly StorageWarning warning = new("回放");
    private readonly Guid sessionId;
    private readonly Func<long> currentFrame;
    private readonly int capacity;
    private readonly Stream? ringFile;
    private readonly ReplayRing? ring;
    private long sequence;
    private int active;
    private bool saving;
    private bool stopping;
    private bool closed;

    internal static ReplayRecorder Start(string directory, Guid sessionId, Func<long> currentFrame) =>
        new(directory, sessionId, currentFrame);

    private ReplayRecorder(string directory, Guid sessionId, Func<long> currentFrame)
    {
        this.sessionId = sessionId;
        this.currentFrame = currentFrame;
        capacity = ReplayCapacity;
        try
        {
            ringFile = OpenSessionFile(directory);
            ring = new ReplayRing(ringFile, capacity);
        }
        catch (Exception error) when (IsFileError(error))
        {
            warning.Report($"本轮回放无法录制。{error.Message}");
        }
    }

    internal ReplayRecorder(Stream file, int capacity)
    {
        currentFrame = () => 0;
        this.capacity = capacity;
        ringFile = file;
        ring = new ReplayRing(file, capacity);
    }

    private static FileStream OpenSessionFile(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, RingFileName);
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                throw new IOException("录制文件路径指向目录。");
            if (new FileInfo(path).Length > 0)
                File.Move(path, path + ".bak", overwrite: true);
        }
        catch (FileNotFoundException)
        {
            // The first session has no file to back up.
        }

        return new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);
    }

    internal bool RecordState(string module, JsonElement state)
    {
        Admit();
        try
        {
            if (ring is null) return false;
            var frame = new RecordFrame(sessionId, currentFrame(), DateTimeOffset.UtcNow, module, state);
            if (frame.Length > capacity)
            {
                warning.Report($"回放漏记一条状态，记录大小为 {frame.Length} 字节，上限为 {capacity} 字节。");
                return false;
            }

            lock (fileLock)
            {
                frame.SetSequence(++sequence);
                ring.Append(frame);
            }
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            warning.Report($"回放漏记一条状态。{error.Message}");
            return false;
        }
        finally
        {
            Release();
        }
    }

    internal void SaveReplay(string directory, string? comment)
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
        if (ring is null || !ring.HasRecords)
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
                ring.CopyTo(destination);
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

    internal void Stop()
    {
        lock (lifetime)
        {
            stopping = true;
            while (active != 0) Monitor.Wait(lifetime);
            if (closed) return;
            closed = true;
            try { ringFile?.Dispose(); }
            catch (Exception error) when (IsFileError(error)) { warning.Report(error.Message); }
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;
}
