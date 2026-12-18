using LinkEts2Nav.Shared;
using System.Runtime.Versioning;

namespace LinkEts2Nav.Input;

[SupportedOSPlatform("windows")]
internal sealed partial class GameInputSession
{
    private const int EventCapacity = 1024;

    private readonly object gate = new();
    private readonly GameStateReceiver receiver;
    private readonly Task receiving;
    private GameInputFrame? frame;
    private bool stopped;

    internal GameInputSession(CancellationToken stopping, Action<Exception> reportException,
        Action<Action> onStop, string pipeName = "LinkEts2Nav.Game")
    {
        Fines = new(gate);
        Tolls = new(gate);
        Ferries = new(gate);
        Trains = new(gate);
        JobCancellations = new(gate);
        JobDeliveries = new(gate);

        receiver = new(new GamePipeReceiver(pipeName), gate);
        receiving = receiver.RunAsync(() => { }, () => { }, (_, gameEvent) => Append(gameEvent),
            stopping, reportException);
        onStop(Stop);
    }

    internal GameInputFrame? Frame
    {
        get { lock (gate) return frame; }
    }

    internal EventStream<GameFine> Fines { get; }
    internal EventStream<GameToll> Tolls { get; }
    internal EventStream<GameFerry> Ferries { get; }
    internal EventStream<GameTrain> Trains { get; }
    internal EventStream<GameJobCancelled> JobCancellations { get; }
    internal EventStream<GameJobDelivered> JobDeliveries { get; }

    internal void SynchronizeFrame()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            frame = receiver.State is { } state ? new GameInputFrame(state) : null;
            Fines.Publish();
            Tolls.Publish();
            BeforePublishingFerries();
            Ferries.Publish();
            Trains.Publish();
            JobCancellations.Publish();
            JobDeliveries.Publish();
        }
    }

    private void Append(GameEvent? gameEvent)
    {
        switch (gameEvent)
        {
            case null: break;
            case GameFine item: Fines.Append(item); break;
            case GameToll item: Tolls.Append(item); break;
            case GameFerry item: Ferries.Append(item); break;
            case GameTrain item: Trains.Append(item); break;
            case GameJobCancelled item: JobCancellations.Append(item); break;
            case GameJobDelivered item: JobDeliveries.Append(item); break;
            default: throw new ArgumentException("Unknown game event.", nameof(gameEvent));
        }
    }

    private void Stop()
    {
        try
        {
            BeforeWaitingForReceiver();
            receiving.GetAwaiter().GetResult();
        }
        finally
        {
            lock (gate)
            {
                stopped = true;
                frame = null;
                Fines.Clear();
                Tolls.Clear();
                Ferries.Clear();
                Trains.Clear();
                JobCancellations.Clear();
                JobDeliveries.Clear();
            }
        }
    }

    partial void BeforePublishingFerries();
    partial void BeforeWaitingForReceiver();

    internal sealed class EventStream<TEvent>(object gate)
    {
        private EventBuffer<TEvent>? buffer = new(EventCapacity);

        private EventBuffer<TEvent> Buffer => buffer ?? throw new ObjectDisposedException(nameof(EventStream<>));

        internal Subscription Subscribe()
        {
            lock (gate) return new(Buffer.Subscribe());
        }

        internal IReadOnlyList<TEvent> ReadNew(Subscription subscription)
        {
            lock (gate) return Buffer.ReadNew(subscription.Receipt);
        }

        // The session holds its gate when appending, publishing or clearing.
        internal void Append(TEvent item) => Buffer.Append(item);
        internal void Publish() => Buffer.Publish();
        internal void Clear() => buffer = null;

        internal sealed class Subscription(EventBuffer<TEvent>.IReceipt receipt) : IDisposable
        {
            internal EventBuffer<TEvent>.IReceipt Receipt => receipt;

            public void Dispose() => receipt.Dispose();
        }
    }
}
