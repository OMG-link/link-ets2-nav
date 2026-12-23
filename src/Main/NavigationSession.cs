using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav;

internal sealed partial class NavigationSession
{
    private readonly ManualResetEventSlim wake;
    private readonly int frameIntervalMs;
    private readonly Stack<Action> cleanup = new();
    private ExceptionDispatchInfo? failure;
    private long frameNumber;
    private SessionRecording? recording;

    private NavigationSession(ManualResetEventSlim wake, CancellationToken stopping, int frameIntervalMs)
    {
        this.wake = wake;
        Stopping = stopping;
        this.frameIntervalMs = frameIntervalMs;
    }

    internal CancellationToken Stopping { get; }
    internal Guid Id { get; } = Guid.NewGuid();
    internal long CurrentFrame() => Interlocked.Read(ref frameNumber);

    // The application exit request survives a restart. Everything else belongs to one session.
    internal static void Run(CancellationToken exit, Action<NavigationSession> initialize, int frameIntervalMs = 200)
    {
        while (!exit.IsCancellationRequested)
        {
            using var wake = new ManualResetEventSlim();
            using var stopping = new CancellationTokenSource();
            var session = new NavigationSession(wake, stopping.Token, frameIntervalMs);
            using var registration = exit.Register(wake.Set);
            if (wake.IsSet) return;

            try
            {
                initialize(session);
                wake.Wait();
            }
            catch (Exception error)
            {
                session.ReportException(error);
            }

            // Keep accepting failures until even the last module has drained its callbacks.
            session.Stop(stopping.Cancel);
            StopModules(session.cleanup, session.ReportException);

            session.failure?.Throw();
            // Only a restart can wake us without a failure or an application exit request.
        }
    }

    internal void RequestRestart()
    {
        BeforeRestart();
        wake.Set();
    }

    // Workers handle expected cancellation before reporting. Keep the first reported exception intact.
    internal void ReportException(Exception error)
    {
        Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
        wake.Set();
    }

    // Register on the main thread as each module starts. Stop in reverse dependency order.
    // Each stop action must wait for its workers and callbacks before releasing their resources.
    internal void OnStop(Action stop) => cleanup.Push(stop);

    internal static void StopModules(Stack<Action> actions, Action<Exception> reportException)
    {
        while (actions.TryPop(out var stop))
        {
            try { stop(); }
            catch (Exception error) { reportException(error); }
        }
    }

    private void Stop(Action stop)
    {
        try { stop(); }
        catch (Exception error) { ReportException(error); }
    }

    internal ReplayRecorder StartRecorder(string directory)
    {
        var recorder = ReplayRecorder.StartRolling(directory, 100_000_000, Id, CurrentFrame);
        OnStop(recorder.Stop);
        return recorder;
    }

    internal SessionRecording ConfigureRecording(ReplayRecorder recorder,
        params (string Module, Func<ReadOnlyMemory<byte>> Capture)[] sources)
    {
        recording = new SessionRecording(recorder, sources);
        return recording;
    }

    [SupportedOSPlatform("windows")]
    internal void StartGameLoop(GameInputSession input, Action? synchronizeMap = null,
        (Func<bool> Prepare, Action<bool> Finish)? source = null)
    {
        synchronizeMap ??= static () => { };
        var saves = input.SubscribeSaveLoads();
        OnStop(saves.Dispose);
        var reconnects = input.SubscribeReconnects();
        OnStop(reconnects.Dispose);

        StartMainLoop(() =>
        {
            BeforeGameFrame(CurrentFrame());
            return RunGameFrame(input, saves, reconnects, synchronizeMap);
        }, source);
    }

    [SupportedOSPlatform("windows")]
    internal static bool RunGameFrame(GameInputSession input, GameInputSession.SessionEventSubscription saves,
        GameInputSession.SessionEventSubscription reconnects, Action continueFrame)
    {
        var module = GameInputSession.ModuleName;
        try
        {
            input.SynchronizeFrame();
            // Reconnection is visible even while waiting for the new connection's first snapshot.
            var saveLoaded = saves.ReadNew();
            var reconnected = reconnects.ReadNew();
            if (saveLoaded || reconnected)
                return true;
            if (input.GetGameAvailability())
            {
                module = "GameDataManager";
                continueFrame();
            }
            return false;
        }
        catch (Exception error)
        {
            error.Data["NavigationModule"] = module;
            throw;
        }
    }

    internal void SetReplayFrame(long frame) => Interlocked.Exchange(ref frameNumber, frame);

    internal bool IsStopping() => wake.IsSet;

    internal void StartMainLoop(Action frame) => StartMainLoop(() =>
    {
        frame();
        return false;
    });

    internal void StartMainLoop(Func<bool> frame, (Func<bool> Prepare, Action<bool> Finish)? source = null)
    {
        if (wake.IsSet) return;
        var thread = new Thread(() => RunFrames(frame, source)) { Name = "Navigation" };
        thread.Start();
        OnStop(thread.Join);
    }

    private void RunFrames(Func<bool> frame, (Func<bool> Prepare, Action<bool> Finish)? source)
    {
        var intervalMs = frameIntervalMs;
        ConfigureFrameInterval(ref intervalMs);
        try
        {
            if (wake.IsSet) return;
            SaveInitialKeyframe();
            var nextStart = Environment.TickCount64;
            while (!wake.IsSet)
            {
                if (source is { } input && !input.Prepare())
                {
                    if (!wake.IsSet) input.Finish(false);
                    return;
                }
                var remaining = nextStart - Environment.TickCount64;
                if (remaining > 0) wake.Wait((int)remaining);
                if (wake.IsSet) return;

                nextStart = Environment.TickCount64 + intervalMs;
                if (ExecuteFrame(frame))
                {
                    if (source is null)
                        RequestRestart();
                    else if (!wake.IsSet)
                        source.Value.Finish(true);
                    return;
                }
            }
        }
        catch (OperationCanceledException error) when (
            Stopping.IsCancellationRequested && error.CancellationToken == Stopping)
        {
            // This frame observed the session's stop request while it was still running.
        }
        catch (Exception error)
        {
            ReportException(error);
        }
    }

    private void SaveInitialKeyframe()
    {
        try { recording?.SaveKeyframe(CurrentFrame()); }
        catch (Exception error)
        {
            AddFrameContext(error, CurrentFrame(), "Replay");
            throw;
        }
    }

    private bool ExecuteFrame(Func<bool> frame)
    {
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var number = Interlocked.Increment(ref frameNumber);
        var module = "Main";
        try
        {
            var restart = frame();
            module = "Replay";
            recording?.FinishFrame(number, startedAt, restart);
            return restart;
        }
        catch (Exception error)
        {
            AddFrameContext(error, number, module);
            throw;
        }
    }

    internal static void AddFrameContext(Exception error, long frame, string module)
    {
        if (!error.Data.Contains("NavigationFrame")) error.Data["NavigationFrame"] = frame;
        if (!error.Data.Contains("NavigationModule")) error.Data["NavigationModule"] = module;
    }

    partial void ConfigureFrameInterval(ref int intervalMs);
    partial void BeforeGameFrame(long frame);
    partial void BeforeRestart();
}
