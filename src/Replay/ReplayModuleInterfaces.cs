namespace LinkEts2Nav.Replay;

public interface IReplayState
{
    ReadOnlyMemory<byte> CaptureKeyframe();
    bool CheckReplayKeyframe(ReadOnlyMemory<byte> data);
    void RestoreReplayKeyframe(ReadOnlyMemory<byte> data);
}

public interface IReplayInput
{
    void AcceptReplayInput(ReadOnlyMemory<byte> data);
}
