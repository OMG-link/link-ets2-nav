using LinkEts2Nav.Shared;
using System.Runtime.Versioning;

namespace LinkEts2Nav.Input;

[SupportedOSPlatform("windows")]
public sealed partial class GameInputSession
{
    private const int EventCapacity = 1024;

    private readonly object gate = new();
    private readonly GameStateReceiver receiver;
    private readonly Task receiving;
    private GameInputFrame? frame;
    private GameLogTail? log;
    private bool connectedOnce;
    private bool stopped;

    public static GameInputSession Start(CancellationToken stopping, Action<Exception> reportException,
        Action<Action> onStop) => new(stopping, reportException, onStop);

    internal GameInputSession(CancellationToken stopping, Action<Exception> reportException,
        Action<Action> onStop, string pipeName = "LinkEts2Nav.Game")
    {
        Fines = new(gate);
        Tolls = new(gate);
        Ferries = new(gate);
        Trains = new(gate);
        JobCancellations = new(gate);
        JobDeliveries = new(gate);
        SaveLoads = new(gate);
        Reconnects = new(gate);

        receiver = new(new GamePipeReceiver(pipeName), gate);
        GameLogTail? preparedLog = null;
        receiving = receiver.RunAsync(OnConnected, () => { }, (_, gameEvent) =>
        {
            if (preparedLog is not null)
            {
                Volatile.Write(ref log, preparedLog);
                preparedLog = null;
            }
            Append(gameEvent);
        }, stopping, reportException, state =>
        {
            // Capture the existing end of the log at the first usable full message, before taking the frame lock.
            if (log is null && state.Game?.UserDirectory is { Length: > 0 } directory)
                preparedLog = new(directory);
        });
        onStop(Stop);
    }

    internal GameInputFrame? Frame
    {
        get { lock (gate) return frame; }
    }

    internal bool IsGameAvailable => Frame is not null;

    internal EventStream<GameFine> Fines { get; }
    internal EventStream<GameToll> Tolls { get; }
    internal EventStream<GameFerry> Ferries { get; }
    internal EventStream<GameTrain> Trains { get; }
    internal EventStream<GameJobCancelled> JobCancellations { get; }
    internal EventStream<GameJobDelivered> JobDeliveries { get; }
    internal EventStream<GameSaveLoaded> SaveLoads { get; }
    internal EventStream<GameReconnected> Reconnects { get; }

    public SessionEventSubscription SubscribeSaveLoads() => Subscribe(SaveLoads);

    public SessionEventSubscription SubscribeReconnects() => Subscribe(Reconnects);

    private static SessionEventSubscription Subscribe<TEvent>(EventStream<TEvent> stream)
    {
        var subscription = stream.Subscribe();
        return new(() => stream.ReadNew(subscription).Count != 0, subscription);
    }

    // A reconnect can be published before the new connection has sent its first snapshot.
    public bool SynchronizeFrame()
    {
        while (true)
        {
            var currentLog = Volatile.Read(ref log);
            var saveLoads = currentLog?.ReadNew() ?? [];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(stopped, this);
                // The first full message may have installed the log while this frame was starting.
                if (!ReferenceEquals(currentLog, log))
                    continue;

                foreach (var saveLoad in saveLoads)
                    SaveLoads.Append(saveLoad);
                frame = receiver.State is { } state ? new GameInputFrame(state, currentLog?.Snapshot() ?? default) : null;
                Fines.Publish();
                Tolls.Publish();
                BeforePublishingFerries();
                Ferries.Publish();
                Trains.Publish();
                JobCancellations.Publish();
                JobDeliveries.Publish();
                SaveLoads.Publish();
                Reconnects.Publish();
                return frame is not null;
            }
        }
    }

    private void OnConnected()
    {
        if (connectedOnce)
            Reconnects.Append(new());
        connectedOnce = true;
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
                Volatile.Write(ref log, null);
                Fines.Clear();
                Tolls.Clear();
                Ferries.Clear();
                Trains.Clear();
                JobCancellations.Clear();
                JobDeliveries.Clear();
                SaveLoads.Clear();
                Reconnects.Clear();
            }
        }
    }

    partial void BeforePublishingFerries();
    partial void BeforeWaitingForReceiver();

    public sealed class SessionEventSubscription : IDisposable
    {
        private readonly Func<bool> readNew;
        private readonly IDisposable subscription;

        internal SessionEventSubscription(Func<bool> readNew, IDisposable subscription)
        {
            this.readNew = readNew;
            this.subscription = subscription;
        }

        // Main only needs to know whether this category has any newly published events.
        public bool ReadNew() => readNew();
        public void Dispose() => subscription.Dispose();
    }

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
