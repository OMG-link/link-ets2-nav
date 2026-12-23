using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav;

internal sealed record ReplayModule(string Name, IReplayState State, IReplayInput Input)
{
    internal (string, Func<ReadOnlyMemory<byte>>) CaptureSource() => (Name, State.CaptureKeyframe);
}

[SupportedOSPlatform("windows")]
internal sealed class ReplayFrameSession(GameInputSession input, ReplayModule[] modules, string continuationModule, Action continueFrame)
{
    private GameInputSession.SessionEventSubscription saves = null!;
    private GameInputSession.SessionEventSubscription reconnects = null!;
    internal IReadOnlyList<ReplayModule> Modules => modules;

    internal void Subscribe(Action<Action> onStop)
    {
        saves = input.SubscribeSaveLoads();
        onStop(saves.Dispose);
        reconnects = input.SubscribeReconnects();
        onStop(reconnects.Dispose);
    }

    internal void RunFrame(long frame)
    {
        var module = GameInputSession.ModuleName;
        try
        {
            NavigationSession.RunGameFrame(input, saves, reconnects, () =>
            {
                module = continuationModule;
                continueFrame();
            });
        }
        catch (Exception error)
        {
            throw ReplayPlayback.ModuleError(frame, module, error);
        }
    }
}

[SupportedOSPlatform("windows")]
internal static class ReplayPlayback
{
    internal static void Run(string path, long? startFrame, Func<Action<Action>, ReplayFrameSession> start,
        Action<long> setFrame, Func<bool> stopping)
    {
        var cleanup = new Stack<Action>();
        ExceptionDispatchInfo? failure = null;
        try { Play(); }
        catch (Exception error) { RecordFailure(error); }
        NavigationSession.StopModules(cleanup, RecordFailure);
        failure?.Throw();

        void RecordFailure(Exception error) => failure ??= ExceptionDispatchInfo.Capture(error);

        void Play()
        {
            ReplayFrameSession? session = null;
            long? current = null;
            InvalidDataException? incompleteStart = null;
            var afterFrameEnd = false;

            using var records = ReplayReader.Read(path).GetEnumerator();
            while (!stopping() && records.MoveNext())
            {
                var (frame, kind, entries) = records.Current;
                if (stopping()) return;

                if (kind == RecordKind.Keyframe)
                {
                    if (current is null && startFrame is not null && startFrame != frame)
                        continue;
                    if (current is not null && (!afterFrameEnd || current != frame))
                        throw new InvalidDataException($"回放第 {frame} 帧 Main 关键帧与最近的帧末记录不一致。");

                    session ??= start(cleanup.Push);
                    var missing = MissingModule(entries, session.Modules);
                    if (missing is not null)
                    {
                        var error = new InvalidDataException($"回放第 {frame} 帧缺少 {missing} 关键帧状态。");
                        if (current is not null || startFrame is not null)
                            throw error;
                        incompleteStart ??= error;
                        continue;
                    }

                    if (entries["Main"].Length != sizeof(long) ||
                        BinaryPrimitives.ReadInt64LittleEndian(entries["Main"].Span) != frame)
                        throw new InvalidDataException($"回放第 {frame} 帧 Main 关键帧中的帧号无效。");

                    if (current is null)
                    {
                        setFrame(frame);
                        current = frame;
                    }
                    else if (Check(frame, session.Modules, entries))
                    {
                        afterFrameEnd = false;
                        continue;
                    }
                    else
                    {
                        session = null;
                        NavigationSession.StopModules(cleanup, RecordFailure);
                        failure?.Throw();
                        session = start(cleanup.Push);
                    }

                    Restore(frame, session, entries, cleanup.Push);
                    afterFrameEnd = false;
                    continue;
                }

                if (current is null)
                    continue;
                if (kind == RecordKind.PluginRestart)
                {
                    if (!afterFrameEnd || current != frame)
                        throw new InvalidDataException($"回放第 {frame} 帧 Main 插件重启记录与最近的帧末记录不一致。");
                    return;
                }

                afterFrameEnd = false;
                if (frame - 1 != current)
                    throw new InvalidDataException($"回放第 {frame} 帧的 {entries.Keys.Single()} 记录帧号不连续，上一帧为 {current}。");
                if (kind == RecordKind.Input)
                {
                    foreach (var module in session!.Modules)
                        if (entries.TryGetValue(module.Name, out var data))
                            InModule(frame, module.Name, () => module.Input.AcceptReplayInput(data));
                    continue;
                }

                if (!entries.TryGetValue("Main", out var end) || end.Length != sizeof(long))
                    throw new InvalidDataException($"回放第 {frame} 帧 Main 帧末记录缺少帧开始时间。");
                setFrame(frame);
                current = frame;
                session!.RunFrame(frame);
                afterFrameEnd = true;
            }

            if (current is null && !stopping())
                throw incompleteStart ?? new InvalidDataException(startFrame is long target
                    ? $"无法开始回放。找不到第 {target} 帧的全局关键帧。"
                    : "无法开始回放。找不到完整的全局关键帧。");
        }
    }

    private static string? MissingModule(IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries,
        IReadOnlyList<ReplayModule> modules)
    {
        if (!entries.ContainsKey("Main")) return "Main";
        foreach (var module in modules)
            if (!entries.ContainsKey(module.Name)) return module.Name;
        return null;
    }

    private static bool Check(long frame, IReadOnlyList<ReplayModule> modules,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries)
    {
        var matches = true;
        foreach (var module in modules)
            InModule(frame, module.Name, () => matches &= module.State.CheckReplayKeyframe(entries[module.Name]));
        return matches;
    }

    private static void Restore(long frame, ReplayFrameSession session,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries, Action<Action> onStop)
    {
        foreach (var module in session.Modules)
            InModule(frame, module.Name, () => module.State.RestoreReplayKeyframe(entries[module.Name]));
        InModule(frame, GameInputSession.ModuleName, () => session.Subscribe(onStop));
    }

    private static void InModule(long frame, string module, Action action)
    {
        try { action(); }
        catch (Exception error) { throw ModuleError(frame, module, error); }
    }

    internal static InvalidDataException ModuleError(long frame, string module, Exception error) =>
        new($"回放第 {frame} 帧的 {module} 模块发生错误。{error.Message}", error);
}
