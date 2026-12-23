using System.Runtime.ExceptionServices;

namespace LinkEts2Nav.Replay;

// The recorder serializes all storage and unit operations with its file lock.
internal interface IReplayStorage
{
    bool HasRecords { get; }
    bool Append(long firstFrame, ReadOnlySpan<byte> unit);
    void CopyTo(Stream destination);
    void Close();
}

internal sealed class ReplayUnits(Guid session, IReplayStorage storage)
{
    internal const int MaximumUnitBytes = 20_000_000;

    private readonly MemoryStream buffer = new();
    private long firstFrame;
    private int completeLength;
    private long sequence;
    private int completedFrames;
    private long? pendingFrame;
    private long? lastFrameEnd;
    private bool stoppedWriting;

    internal bool AcceptsRecords => !Volatile.Read(ref stoppedWriting);
    internal bool HasRecords => completeLength != 0 || storage.HasRecords;

    internal void Write(long frame, ReplayRecord record)
    {
        var keyframe = record.Kind == RecordKind.Keyframe;
        if (pendingFrame is { } pending && (frame != pending || keyframe))
            throw new InvalidOperationException($"第 {pending} 帧尚未结束。");
        if (record.Kind == RecordKind.PluginRestart && lastFrameEnd != frame)
            throw new InvalidOperationException($"插件重启记录必须紧随同一帧的帧末记录。当前帧为 {frame}。");
        if (!keyframe && buffer.Length == 0)
            throw new InvalidOperationException("追加回放数据前须先保存全局关键帧。");

        if (completedFrames == 50 && record.Kind is RecordKind.Input or RecordKind.FrameEnd)
            throw new InvalidOperationException($"回放第 {firstFrame} 帧所在单元已包含 50 个插件帧。");

        var size = record.Size + (keyframe ? 0 : buffer.Length);
        if (size > MaximumUnitBytes)
            throw new InvalidOperationException(
                $"回放第 {frame} 帧所在单元预计占用 {size} 字节，超过单元上限 {MaximumUnitBytes} 字节。");

        if (keyframe)
        {
            FlushUnit();
            if (!AcceptsRecords) return;
            firstFrame = frame;
            completedFrames = 0;
        }

        record.Write(buffer, session, sequence + 1, frame);
        sequence++;
        if (record.Kind == RecordKind.FrameEnd) completedFrames++;
        lastFrameEnd = record.Kind == RecordKind.FrameEnd ? frame : null;
        pendingFrame = record.Kind == RecordKind.Input ? frame : null;
        if (pendingFrame is null)
            completeLength = (int)buffer.Length;
    }

    private void FlushUnit()
    {
        if (completeLength == 0) return;

        var length = completeLength;
        completeLength = 0;
        try
        {
            if (!storage.Append(firstFrame, buffer.GetBuffer().AsSpan(0, length)))
                Volatile.Write(ref stoppedWriting, true);
        }
        catch
        {
            // A stream may have accepted part of the unit. Never retry that unit during cleanup.
            Volatile.Write(ref stoppedWriting, true);
            throw;
        }
        finally { buffer.SetLength(0); }
    }

    internal void CopyTo(Stream destination)
    {
        storage.CopyTo(destination);
        destination.Write(buffer.GetBuffer().AsSpan(0, completeLength));
    }

    internal void Close()
    {
        ExceptionDispatchInfo? writeFailure = null;
        try { FlushUnit(); }
        catch (Exception error) { writeFailure = ExceptionDispatchInfo.Capture(error); }

        buffer.Dispose();
        try { storage.Close(); }
        catch when (writeFailure is not null)
        {
            // Preserve the original write failure if closing also fails.
        }
        writeFailure?.Throw();
    }
}
