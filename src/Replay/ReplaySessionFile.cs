using LinkEts2Nav.Diagnostics;

namespace LinkEts2Nav.Replay;

internal sealed class ReplaySessionFile(string path, long budget, IModuleLogger log) : IReplayStorage
{
    private readonly FileStream file = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);
    private long completeLength;

    bool IReplayStorage.HasRecords => completeLength != 0;

    bool IReplayStorage.Append(long firstFrame, ReadOnlySpan<byte> unit)
    {
        var total = completeLength + unit.Length;
        if (total > budget)
        {
            log.Write(DiagnosticLevel.Warning, "回放单元无法在预算内完整写入，已停止录制。首个舍弃单元从第 {Frame} 帧开始，预计总量 {Total} 字节，预算 {Budget} 字节。",
                firstFrame, total, budget);
            return false;
        }

        file.Position = completeLength;
        file.Write(unit);
        file.Flush();
        completeLength = total;
        return true;
    }

    void IReplayStorage.CopyTo(Stream destination) =>
        ReplaySegments.CopyPrefix(file, completeLength, destination, new byte[64 * 1024]);

    void IReplayStorage.Close() => file.Dispose();
}
