using System.Buffers.Binary;
using System.Runtime.Versioning;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav;

[SupportedOSPlatform("windows")]
internal static class ReplayPlayback
{
    internal static void Run(string path, long? startFrame, GameInputSession input, Action<long> setFrame,
        Action executeFrame, Func<bool> stopping)
    {
        using var saveLoads = input.SubscribeSaveLoads();
        using var reconnects = input.SubscribeReconnects();
        long? current = null;
        var afterFrameEnd = false;
        foreach (var (frame, kind, entries) in ReplayReader.Read(path))
        {
            if (stopping())
                return;

            if (kind == RecordKind.PluginRestart)
            {
                if (current is null)
                    continue;
                if (!afterFrameEnd || frame != current)
                    throw new InvalidDataException("插件重启记录与最近结束的插件帧不一致。");
                return;
            }
            afterFrameEnd = false;

            if (kind == RecordKind.Keyframe)
            {
                if (current is null && startFrame is not null && startFrame != frame)
                    continue;
                if (!entries.TryGetValue(GameInputSession.ModuleName, out var state) || state.IsEmpty ||
                    !entries.TryGetValue("Main", out var main) || main.Length != sizeof(long) ||
                    BinaryPrimitives.ReadInt64LittleEndian(main.Span) != frame)
                {
                    if (current is null)
                        continue;
                    throw new InvalidDataException($"回放第 {frame} 帧缺少完整的全局关键帧。");
                }
                if (current is long last && frame != last)
                    throw new InvalidDataException("回放关键帧与最近结束的插件帧不一致。");

                setFrame(frame);
                input.RestoreReplayKeyframe(frame, state);
                current = frame;
                continue;
            }

            if (current is null)
                continue;
            if (frame - 1 != current)
                throw new InvalidDataException("回放输入或帧末记录的帧号不连续。");

            if (kind == RecordKind.Input)
            {
                if (entries.TryGetValue(GameInputSession.ModuleName, out var data))
                    input.AcceptReplayInput(data);
                continue;
            }

            if (!entries.TryGetValue("Main", out var end) || end.Length != sizeof(long))
                throw new InvalidDataException("回放帧末记录缺少帧开始时间。");
            setFrame(frame);
            current = frame;
            NavigationSession.RunGameFrame(input, saveLoads, reconnects, executeFrame);
            afterFrameEnd = true;
        }

        if (current is null && !stopping())
            throw new InvalidDataException("无法开始回放。找不到包含 GameInput 状态的完整关键帧。");
    }
}
