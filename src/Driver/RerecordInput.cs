using System.Runtime.Versioning;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using ReplayRow = (long Frame, LinkEts2Nav.Replay.RecordKind Kind,
    System.Collections.Generic.IReadOnlyDictionary<string, System.ReadOnlyMemory<byte>> Entries);

namespace LinkEts2Nav;

[SupportedOSPlatform("windows")]
internal sealed class RerecordInput(IEnumerator<ReplayRow> records, Func<bool> stopping) : IDisposable
{
    internal bool ReadInitialKeyframe()
    {
        if (!MoveNext())
        {
            if (stopping()) return false;
            throw new InvalidDataException("无法重录。原回放缺少第 0 帧全局关键帧。");
        }

        var (frame, kind, entries) = records.Current;
        if (frame != 0 || kind != RecordKind.Keyframe)
            throw new InvalidDataException($"无法重录。原回放首条记录无效（第 {frame} 帧），应为第 0 帧全局关键帧。");
        SessionRecording.ValidateDriverKeyframe(frame, entries);
        return true;
    }

    internal bool PrepareFrame(long nextFrame, IReplayInput input)
    {
        var injected = false;
        while (MoveNext())
        {
            var (frame, kind, entries) = records.Current;
            if (kind == RecordKind.Input && entries.TryGetValue(GameInputSession.ModuleName, out var data))
            {
                CheckFrame(frame, nextFrame);
                try { input.AcceptReplayInput(data); }
                catch (Exception error)
                {
                    NavigationSession.AddFrameContext(error, frame);
                    throw;
                }
                injected = true;
            }
            else if (kind == RecordKind.FrameEnd)
            {
                ValidateFrameEnd(frame, nextFrame, entries);
                return true;
            }
        }

        if (injected && !stopping())
            throw new InvalidDataException($"原回放第 {nextFrame} 帧未结束，已注入的输入缺少对应的帧末记录。");
        return false;
    }

    internal void CheckRestart(long restartFrame)
    {
        var nextFrame = restartFrame + 1;
        while (MoveNext())
        {
            var (frame, kind, entries) = records.Current;
            if (kind != RecordKind.FrameEnd &&
                (kind != RecordKind.Input || !entries.ContainsKey(GameInputSession.ModuleName)))
                continue;

            try
            {
                if (kind == RecordKind.FrameEnd)
                    ValidateFrameEnd(frame, nextFrame, entries);
                else
                    CheckFrame(frame, nextFrame);
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"重录在第 {restartFrame} 帧触发插件重启。{error.Message}", error);
            }

            throw new InvalidDataException($"重录在第 {restartFrame} 帧触发插件重启，原回放仍有第 {frame} 帧。");
        }
    }

    private bool MoveNext() => !stopping() && records.MoveNext() && !stopping();

    private static void ValidateFrameEnd(long frame, long expected, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries)
    {
        CheckFrame(frame, expected);
        if (!entries.TryGetValue(NavigationSession.ModuleName, out var time))
            throw new InvalidDataException($"原回放第 {frame} 帧的帧末记录缺少 {NavigationSession.ModuleName} 条目。");
        if (time.Length != sizeof(long))
            throw new InvalidDataException($"原回放第 {frame} 帧的帧末记录缺少有效的帧开始时间。");
    }

    private static void CheckFrame(long frame, long expected)
    {
        if (frame != expected)
            throw new InvalidDataException($"原回放第 {frame} 帧的记录帧号不连续，应为第 {expected} 帧。");
    }

    public void Dispose() => records.Dispose();
}
