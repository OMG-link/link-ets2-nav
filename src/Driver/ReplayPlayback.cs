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
internal sealed class ReplayFrameSession(GameInputSession input, ReplayModule[] modules, Action continueFrame)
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

    internal void RunFrame() => NavigationSession.RunGameFrame(input, saves, reconnects, continueFrame);
}

[SupportedOSPlatform("windows")]
internal static class ReplayPlayback
{
    internal static void Run(string path, long? startFrame, Func<ModuleLifetime, ReplayFrameSession> start,
        Action<long> setFrame, Func<bool> stopping)
    {
        ExceptionDispatchInfo? failure = null;
        var lifetime = new ModuleLifetime(RecordFailure);
        try { Play(); }
        catch (Exception error) { RecordFailure(error); }
        finally { lifetime.Dispose(); }
        failure?.Throw();

        void RecordFailure(Exception error) =>
            Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);

        void Play()
        {
            ReplayFrameSession? session = null;
            long? current = null;
            InvalidDataException? incompleteStart = null;
            var afterFrameEnd = false;

            using var records = ReplayReader.Read(path).GetEnumerator();
            while (!stopping() && Volatile.Read(ref failure) is null && records.MoveNext())
            {
                var (frame, kind, entries) = records.Current;
                if (stopping()) return;

                // Reading the next record can fail before its frame number is known.
                try
                {
                    if (kind == RecordKind.Keyframe)
                    {
                        ApplyKeyframe(frame, entries);
                        continue;
                    }

                    if (current is null)
                        continue;
                    if (kind == RecordKind.PluginRestart)
                    {
                        if (!afterFrameEnd || current != frame)
                            throw new InvalidDataException("插件重启记录与最近的帧末记录不一致。");
                        return;
                    }

                    afterFrameEnd = false;
                    if (frame - 1 != current)
                        throw new InvalidDataException($"回放记录帧号不连续，上一帧为 {current}。");
                    if (kind == RecordKind.Input)
                    {
                        foreach (var module in session!.Modules)
                            if (entries.TryGetValue(module.Name, out var data))
                                module.Input.AcceptReplayInput(data);
                        continue;
                    }

                    if (!entries.TryGetValue(NavigationSession.ModuleName, out var end) || end.Length != sizeof(long))
                        throw new InvalidDataException("回放帧末记录缺少帧开始时间。");
                    setFrame(frame);
                    current = frame;
                    session!.RunFrame();
                    afterFrameEnd = true;
                }
                catch (Exception error)
                {
                    NavigationSession.AddFrameContext(error, frame);
                    throw;
                }
            }

            if (current is null && !stopping())
                throw incompleteStart ?? new InvalidDataException(startFrame is long target
                    ? $"无法开始回放。找不到第 {target} 帧的全局关键帧。"
                    : "无法开始回放。找不到完整的全局关键帧。");

            void ApplyKeyframe(long frame, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries)
            {
                if (current is null && startFrame is not null && startFrame != frame)
                    return;
                if (current is not null && (!afterFrameEnd || current != frame))
                    throw new InvalidDataException("回放关键帧与最近的帧末记录不一致。");
                afterFrameEnd = false;

                session ??= start(lifetime);
                var missing = MissingModule(entries, session.Modules);
                if (missing is not null)
                {
                    var error = new InvalidDataException($"回放缺少 {missing} 关键帧状态。");
                    if (current is not null || startFrame is not null)
                        throw error;
                    NavigationSession.AddFrameContext(error, frame);
                    incompleteStart ??= error;
                    return;
                }

                SessionRecording.ValidateDriverKeyframe(frame, entries);
                if (current is null)
                {
                    setFrame(frame);
                    current = frame;
                }
                else
                {
                    var matches = true;
                    foreach (var module in session.Modules)
                        matches &= module.State.CheckReplayKeyframe(entries[module.Name]);
                    if (matches) return;

                    session = null;
                    lifetime.Dispose();
                    failure?.Throw();
                    lifetime = new ModuleLifetime(RecordFailure);
                    session = start(lifetime);
                }

                foreach (var module in session.Modules)
                    module.State.RestoreReplayKeyframe(entries[module.Name]);
                session.Subscribe(lifetime.OnStop);
            }
        }
    }

    private static string? MissingModule(IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries,
        IReadOnlyList<ReplayModule> modules)
    {
        if (!entries.ContainsKey(NavigationSession.ModuleName)) return NavigationSession.ModuleName;
        foreach (var module in modules)
            if (!entries.ContainsKey(module.Name)) return module.Name;
        return null;
    }
}
