using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav;

internal sealed partial class NavigationSession
{
    private readonly ManualResetEventSlim wake;
    private readonly Stack<Action> cleanup = new();
    private ExceptionDispatchInfo? failure;
    private long frameNumber;
    private SessionRecording? recording;

    private NavigationSession(ManualResetEventSlim wake, CancellationToken stopping)
    {
        this.wake = wake;
        Stopping = stopping;
    }

    internal CancellationToken Stopping { get; }
    internal Guid Id { get; } = Guid.NewGuid();
    internal long CurrentFrame() => Interlocked.Read(ref frameNumber);

    // The application exit request survives a restart. Everything else belongs to one session.
    internal static void Run(CancellationToken exit, Action<NavigationSession> initialize)
    {
        while (!exit.IsCancellationRequested)
        {
            using var wake = new ManualResetEventSlim();
            using var stopping = new CancellationTokenSource();
            var session = new NavigationSession(wake, stopping.Token);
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
    internal void StartGameLoop(GameInputSession input, Action? synchronizeMap = null)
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
        });
    }

    [SupportedOSPlatform("windows")]
    internal static bool RunGameFrame(GameInputSession input, GameInputSession.SessionEventSubscription saves,
        GameInputSession.SessionEventSubscription reconnects, Action continueFrame)
    {
        input.SynchronizeFrame();
        // Reconnection is visible even while waiting for the new connection's first snapshot.
        var saveLoaded = saves.ReadNew();
        var reconnected = reconnects.ReadNew();
        if (saveLoaded || reconnected)
            return true;
        if (input.GetGameAvailability())
            continueFrame();
        return false;
    }

    internal void SetReplayFrame(long frame) => Interlocked.Exchange(ref frameNumber, frame);

    internal bool IsStopping() => wake.IsSet;

    internal void StartMainLoop(Action frame) => StartMainLoop(() =>
    {
        frame();
        return false;
    });

    internal void StartMainLoop(Func<bool> frame)
    {
        if (wake.IsSet) return;
        var thread = new Thread(() => RunFrames(frame)) { Name = "Navigation" };
        thread.Start();
        OnStop(thread.Join);
    }

    private void RunFrames(Func<bool> frame)
    {
        var intervalMs = 200;
        ConfigureFrameInterval(ref intervalMs);
        try
        {
            if (wake.IsSet) return;
            recording?.SaveKeyframe(CurrentFrame());
            while (!wake.IsSet)
            {
                var next = Environment.TickCount64 + intervalMs;
                var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var number = Interlocked.Increment(ref frameNumber);
                var restart = frame();
                recording?.FinishFrame(number, startedAt, restart);
                if (restart)
                {
                    RequestRestart();
                    return;
                }
                var remaining = next - Environment.TickCount64;
                if (remaining > 0) wake.Wait((int)remaining);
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

    partial void ConfigureFrameInterval(ref int intervalMs);
    partial void BeforeGameFrame(long frame);
    partial void BeforeRestart();
}
