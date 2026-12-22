using System.Collections.Concurrent;
using System.IO.Pipes;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav.Tests;

internal sealed class GamePipeSession : IDisposable
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly string name = $"LinkEts2Nav.GameInput.Test.{Guid.NewGuid():N}";
    private readonly CancellationTokenSource exit = new();
    private readonly BlockingCollection<(byte Type, GameState? State)> commits = new();
    private readonly SemaphoreSlim connections = new(0);
    private readonly Task navigation;
    private NamedPipeServerStream? pipe;

    internal GameInputSession Session { get; }
    internal CancellationToken Stopping { get; }
    internal GameState? DynamicState { get; private set; }
    internal int ReportCount => reportCount;

    private int reportCount;

    internal GamePipeSession(ReplayRecorder? recorder = null, DiagnosticLog? diagnostics = null)
    {
        var initialized = new TaskCompletionSource<(GameInputSession, CancellationToken)>();
        GameStateReceiver.Committed = (type, state) => commits.Add((type, state));
        GameStateReceiver.Connected = () => connections.Release();
        navigation = Task.Factory.StartNew(() =>
        {
            try
            {
                NavigationSession.Run(exit.Token, owner =>
                {
                    var sessionRecorder = recorder ?? ReplayRecorder.StartReplay();
                    var sessionDiagnostics = diagnostics ?? DiagnosticLog.Start(null, owner.Id,
                        owner.CurrentFrame, DiagnosticLevel.Information);
                    if (diagnostics is null)
                        owner.OnStop(sessionDiagnostics.Stop);
                    if (recorder is null)
                        owner.OnStop(sessionRecorder.Stop);
                    var session = new GameInputSession(owner.Stopping, error =>
                    {
                        Interlocked.Increment(ref reportCount);
                        owner.ReportException(error);
                    }, owner.OnStop, sessionRecorder, sessionDiagnostics, name);
                    initialized.SetResult((session, owner.Stopping));
                });
            }
            catch (Exception error)
            {
                initialized.TrySetException(error);
                throw;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        (Session, Stopping) = initialized.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
    }

    internal void Connect()
    {
        ClosePipe();
        pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Message,
            PipeOptions.Asynchronous, 0, 128 * 1024);
        pipe.WaitForConnectionAsync().WaitAsync(Timeout).GetAwaiter().GetResult();
        if (!connections.Wait(Timeout))
            throw new TimeoutException("The game receiver did not observe the pipe connection.");
    }

    internal void Send(byte[] message) =>
        pipe!.WriteAsync(message.AsMemory()).AsTask().WaitAsync(Timeout).GetAwaiter().GetResult();

    internal void Commit(byte[] message)
    {
        Send(message);
        ExpectCommit(message[1]);
    }

    internal void ExpectCommit(byte type)
    {
        if (!commits.TryTake(out var commit, Timeout))
        {
            if (navigation.IsCompleted)
                navigation.GetAwaiter().GetResult();
            throw new TimeoutException($"No commit for message {type:X2}.");
        }
        Check.Equal(type, commit.Type);
        DynamicState = commit.State;
    }

    internal void ClosePipe()
    {
        pipe?.Dispose();
        pipe = null;
    }

    internal Task RequestStop()
    {
        exit.Cancel();
        return navigation;
    }

    public void Dispose()
    {
        try
        {
            RequestStop().WaitAsync(Timeout).GetAwaiter().GetResult();
            Check.Equal(0, ReportCount);
        }
        finally
        {
            ClosePipe();
            GameStateReceiver.Committed = null;
            GameStateReceiver.Connected = null;
            GameStateReceiver.Validated = null;
            GameStateReceiver.Disconnecting = null;
            GameStateReceiver.Disconnected = null;
            GameInputSession.WaitingForReceiver = null;
            GameInputSession.Publishing = null;
            GameInputFrame.Copying = null;
            exit.Dispose();
            commits.Dispose();
            connections.Dispose();
        }
    }
}
