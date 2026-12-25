using LinkEts2Nav.Diagnostics;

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
    private const string ModuleName = "Replay";
    internal const string ReplayFileName = "replay.log";
    internal const string CommentFileName = "comment.txt";

    private const string NoReplay = "当前会话没有可保存的回放。";

    private readonly object lifetime = new();
    private readonly object fileLock = new();
    private readonly LiveRecording? live;
    private bool exportCleanupReported;
    private int active;
    private bool saving;
    private bool stopping;
    private bool closed;

    public static ReplayRecorder StartRolling(string cacheDirectory, long recordingBudgetBytes,
        Guid sessionId, Func<long> currentFrame, IModuleLoggerRegistry diagnostics)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordingBudgetBytes);
        var log = diagnostics.Register(ModuleName);
        return new(sessionId, currentFrame, new ReplaySegments(cacheDirectory, recordingBudgetBytes, log), log);
    }

    public static ReplayRecorder StartFullSession(string outputFilePath, long recordingBudgetBytes,
        Guid sessionId, Func<long> currentFrame, IModuleLoggerRegistry diagnostics)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordingBudgetBytes);
        var log = diagnostics.Register(ModuleName);
        return new(sessionId, currentFrame, new ReplaySessionFile(outputFilePath, recordingBudgetBytes, log), log);
    }

    public static ReplayRecorder StartBlackHole() => new();

    private ReplayRecorder() { }

    private sealed record LiveRecording(ReplayUnits Units, Func<long> CurrentFrame, IModuleLogger Log);

    private ReplayRecorder(Guid sessionId, Func<long> currentFrame, IReplayStorage storage, IModuleLogger log) =>
        live = new(new ReplayUnits(sessionId, storage), currentFrame, log);

    public void SaveKeyframe(IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)> states) =>
        Submit(RecordKind.Keyframe, states, null, []);

    public void AppendData(string module, ReadOnlySpan<byte> data) =>
        Submit(RecordKind.Input, null, module, data);

    public void AppendPluginRestart() =>
        Submit(RecordKind.PluginRestart, null, null, []);

    private void Submit(RecordKind kind, IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)>? states,
        string? module, ReadOnlySpan<byte> data)
    {
        Admit();
        try
        {
            if (live is not { } recording || !recording.Units.AcceptsRecords) return;

            var frame = recording.CurrentFrame();
            lock (fileLock)
            {
                if (!recording.Units.AcceptsRecords) return;
                var record = kind switch
                {
                    RecordKind.Keyframe => new ReplayRecord(states!),
                    RecordKind.PluginRestart => ReplayRecord.PluginRestart(),
                    _ => new ReplayRecord(module!, data)
                };
                recording.Units.Write(frame, record);
            }
        }
        finally { Release(); }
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
                Export(recording, directory, comment);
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

    private void Export(LiveRecording recording, string directory, string? comment)
    {
        if (!recording.Units.HasRecords)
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
                recording.Units.CopyTo(destination);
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
                    if (!exportCleanupReported)
                    {
                        exportCleanupReported = true;
                        recording.Log.Write(DiagnosticLevel.Warning, "清理回放导出临时目录 {Directory} 失败。{Reason}",
                            temporary, error.Message);
                    }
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
            live?.Units.Close();
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;
}
