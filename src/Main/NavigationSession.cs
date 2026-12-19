using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using LinkEts2Nav.Input;

namespace LinkEts2Nav;

internal sealed class NavigationSession
{
    private readonly ManualResetEventSlim wake;
    private readonly Stack<Action> cleanup = new();
    private ExceptionDispatchInfo? failure;
    private long frameNumber;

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
            while (session.cleanup.TryPop(out var stop))
                session.Stop(stop);

            session.failure?.Throw();
            // Only a restart can wake us without a failure or an application exit request.
        }
    }

    internal void RequestRestart() => wake.Set();

    // Workers handle expected cancellation before reporting. Keep the first reported exception intact.
    internal void ReportException(Exception error)
    {
        Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
        wake.Set();
    }

    // Register on the main thread as each module starts. Stop in reverse dependency order.
    // Each stop action must wait for its workers and callbacks before releasing their resources.
    internal void OnStop(Action stop) => cleanup.Push(stop);

    private void Stop(Action stop)
    {
        try { stop(); }
        catch (Exception error) { ReportException(error); }
    }

    [SupportedOSPlatform("windows")]
    internal void StartGameLoop(GameInputSession input)
    {
        var saves = input.SubscribeSaveLoads();
        OnStop(saves.Dispose);
        var reconnects = input.SubscribeReconnects();
        OnStop(reconnects.Dispose);

        StartMainLoop(() =>
        {
            var available = input.SynchronizeFrame();
            // Reconnection is visible even while waiting for the new connection's first snapshot.
            var saveLoaded = saves.ReadNew();
            var reconnected = reconnects.ReadNew();
            if (saveLoaded || reconnected)
            {
                RequestRestart();
                return;
            }

            if (!available) return;
        });
    }

    internal void StartMainLoop(Action frame)
    {
        if (wake.IsSet) return;
        var thread = new Thread(() => RunFrames(frame)) { Name = "Navigation" };
        thread.Start();
        OnStop(thread.Join);
    }

    private void RunFrames(Action frame)
    {
        const int intervalMs = 200;
        try
        {
            while (!wake.IsSet)
            {
                var next = Environment.TickCount64 + intervalMs;
                Interlocked.Increment(ref frameNumber);
                frame();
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
}
