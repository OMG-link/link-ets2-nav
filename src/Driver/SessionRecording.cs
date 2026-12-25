using System.Buffers.Binary;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav;

// Ordinary inputs go straight from each module to ReplayRecorder. The driver gathers state only at a boundary.
internal sealed class SessionRecording(ReplayRecorder recorder,
    IReadOnlyList<(string Module, Func<ReadOnlyMemory<byte>> Capture)> sources)
{
    private const int KeyframeInterval = 50;
    internal long LastCompleteFrame { get; private set; }

    internal void SaveKeyframe(long frame)
    {
        var states = new (string Module, ReadOnlyMemory<byte> Data)[sources.Count + 1];
        var driver = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(driver, frame);
        states[0] = (NavigationSession.ModuleName, driver);
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            states[i + 1] = (source.Module, source.Capture());
        }
        recorder.SaveKeyframe(states);
    }

    internal static void ValidateDriverKeyframe(long frame, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries)
    {
        if (!entries.TryGetValue(NavigationSession.ModuleName, out var data))
            throw new InvalidDataException($"回放第 {frame} 帧缺少 {NavigationSession.ModuleName} 关键帧状态。");
        if (data.Length != sizeof(long) || BinaryPrimitives.ReadInt64LittleEndian(data.Span) != frame)
            throw new InvalidDataException($"回放第 {frame} 帧 {NavigationSession.ModuleName} 关键帧中的帧号无效。");
    }

    internal void FinishFrame(long frame, long startedAt, bool restart)
    {
        Span<byte> end = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(end, startedAt);
        recorder.AppendData(NavigationSession.ModuleName, end);
        LastCompleteFrame = frame;
        if (restart)
            recorder.AppendPluginRestart();
        else if (frame % KeyframeInterval == 0)
            SaveKeyframe(frame);
    }
}
