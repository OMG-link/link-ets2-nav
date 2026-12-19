using System.Buffers.Binary;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav;

// Ordinary inputs go straight from each module to ReplayRecorder. Main gathers state only at a boundary.
internal sealed class SessionRecording(ReplayRecorder recorder,
    IReadOnlyList<(string Module, Func<ReadOnlyMemory<byte>> Capture)> sources)
{
    private const int KeyframeInterval = 50;
    internal long LastCompleteFrame { get; private set; }
    internal bool NeedsKeyframe { get; private set; } = true;

    internal bool SaveKeyframe(long frame)
    {
        var states = new (string Module, ReadOnlyMemory<byte> Data)[sources.Count + 1];
        var main = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(main, frame);
        states[0] = ("Main", main);
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            states[i + 1] = (source.Module, source.Capture());
        }
        NeedsKeyframe = !recorder.SaveKeyframe(states);
        return !NeedsKeyframe;
    }

    internal void FinishFrame(long frame, long startedAt)
    {
        Span<byte> end = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(end, startedAt);
        var complete = recorder.AppendData("Main", end);
        if (complete) LastCompleteFrame = frame;
        // A failed append also rejects the end marker. Recover at the current frame boundary.
        if (!NeedsKeyframe && (!complete || frame % KeyframeInterval == 0))
            SaveKeyframe(frame);
    }
}
