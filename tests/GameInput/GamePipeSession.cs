using System.Collections.Concurrent;
using System.IO.Pipes;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav.Tests;

internal sealed class TestReplayAppender(Action<string, ReadOnlySpan<byte>>? append = null) : IReplayAppender
{
    public void AppendData(string module, ReadOnlySpan<byte> data) => append?.Invoke(module, data);
}

internal sealed class GamePipeSession : IDisposable
{
    internal sealed class SilentDiagnostics : IModuleLoggerRegistry, IModuleLogger
    {
        public IModuleLogger Register(string module)
        {
            Check.Equal(GameInputSession.ModuleName, module);
            return this;
        }

        public void Write(DiagnosticLevel level, string messageTemplate, params object?[] values) { }
    }

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly string name = $"LinkEts2Nav.GameInput.Test.{Guid.NewGuid():N}";
    private readonly CancellationTokenSource exit = new();
    private readonly BlockingCollection<byte> enqueued = new();
    private readonly SemaphoreSlim connections = new(0);
    private readonly Task navigation;
    private NamedPipeServerStream? pipe;

    internal GameInputSession Session { get; }
    internal CancellationToken Stopping { get; }
    internal GameState? DynamicState => Session.DynamicState();
    internal int ReportCount => reportCount;

    private int reportCount;

    internal GamePipeSession(IReplayAppender? recorder = null, IModuleLoggerRegistry? diagnostics = null)
    {
        var initialized = new TaskCompletionSource<(GameInputSession, CancellationToken)>();
        ReceiverObservations.MessageEnqueued = type => enqueued.Add(type);
        ReceiverObservations.Connected = () => connections.Release();
        navigation = Task.Factory.StartNew(() =>
        {
            try
            {
                NavigationSession.Run(exit.Token, owner =>
                {
                    var context = owner.Modules.CreateContext(diagnostics ?? new SilentDiagnostics(), error =>
                    {
                        Interlocked.Increment(ref reportCount);
                        owner.ReportException(error);
                    });
                    var session = GameInputSession.Start(context, recorder ?? new TestReplayAppender(), name);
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

    internal void Enqueue(byte[] message)
    {
        Send(message);
        ExpectEnqueued(message[1]);
    }

    internal void ExpectEnqueued(byte type)
    {
        if (!enqueued.TryTake(out var queuedType, Timeout))
        {
            if (navigation.IsCompleted)
                navigation.GetAwaiter().GetResult();
            throw new TimeoutException($"Message {type:X2} was not queued.");
        }
        Check.Equal(type, queuedType);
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
            ReceiverObservations.MessageEnqueued = null;
            ReceiverObservations.Connected = null;
            ReceiverObservations.Enqueuing = null;
            ReceiverObservations.TakingBatch = null;
            ReceiverObservations.Disconnected = null;
            ReceiverObservations.WaitingForReceiver = null;
            ReceiverObservations.Processing = null;
            ReceiverObservations.Publishing = null;
            ReceiverObservations.Copying = null;
            exit.Dispose();
            enqueued.Dispose();
            connections.Dispose();
        }
    }
}
