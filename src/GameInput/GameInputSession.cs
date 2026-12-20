using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Shared;
using System.Runtime.Versioning;

namespace LinkEts2Nav.Input;

[SupportedOSPlatform("windows")]
public sealed partial class GameInputSession
{
    public const string ModuleName = "GameInput";
    private const int EventCapacity = 1024;

    private readonly object gate = new();
    private readonly GameStateReceiver? receiver;
    private readonly Task receiving = Task.CompletedTask;
    private readonly ReplayRecorder? recorder;
    private readonly ModuleLogger? logger;
    private readonly GameStateDecoder? replayDecoder;
    private List<GamePipeInput>? pendingPipe;
    private GameReplayFrame? pendingReplay;
    private bool hasReplayKeyframe;
    private PublishedFrame publishedFrame = new(default, null);
    private GameLogTail? log;
    private GameLogParser frameLog = new();
    private GameConnection connection;
    private bool stopped;

    public static GameInputSession Start(CancellationToken stopping, Action<Exception> reportException,
        Action<Action> onStop, ReplayRecorder recorder, DiagnosticLog diagnostics) =>
        new(stopping, reportException, onStop, recorder: recorder, diagnostics: diagnostics);

    public static GameInputSession StartReplay(Action<Action> onStop, DiagnosticLog? diagnostics = null)
    {
        var session = new GameInputSession(diagnostics, replay: true);
        onStop(session.Stop);
        return session;
    }

    private GameInputSession(DiagnosticLog? diagnostics, bool replay)
    {
        logger = diagnostics?.Register(ModuleName);
        if (replay)
            replayDecoder = new();

        Fines = new(gate);
        Tolls = new(gate);
        Ferries = new(gate);
        Trains = new(gate);
        JobCancellations = new(gate);
        JobDeliveries = new(gate);
        SaveLoads = new(gate);
        Reconnects = new(gate);
    }

    internal GameInputSession(CancellationToken stopping, Action<Exception> reportException,
        Action<Action> onStop, string pipeName = "LinkEts2Nav.Game",
        ReplayRecorder? recorder = null, DiagnosticLog? diagnostics = null) : this(diagnostics, replay: false)
    {
        this.recorder = recorder;
        if (recorder is not null)
            pendingPipe = [];

        receiver = new(new GamePipeReceiver(pipeName), gate);
        GameLogTail? preparedLog = null;
        receiving = receiver.RunAsync(OnConnected, OnDisconnected, (message, gameEvent) =>
        {
            if (preparedLog is not null)
            {
                Volatile.Write(ref log, preparedLog);
                preparedLog = null;
            }
            pendingPipe?.Add(new(GamePipeInputKind.Message, message.Raw));
            Append(gameEvent);
        }, stopping, reportException, state =>
        {
            // Capture the existing end of the log at the first usable full message, before taking the frame lock.
            if (log is null && state.Game?.UserDirectory is { Length: > 0 } directory)
                preparedLog = new(directory);
        });
        onStop(Stop);
    }

    internal PublishedFrame FrameSnapshot => Volatile.Read(ref publishedFrame);
    internal GameInputFrame? Frame => FrameSnapshot.Frame;
    internal bool IsGameAvailable => FrameSnapshot.IsGameAvailable;
    public bool GetGameAvailability() => IsGameAvailable;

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
    public void SynchronizeFrame()
    {
        if (replayDecoder is not null)
        {
            SynchronizeReplayFrame(replayDecoder);
            return;
        }

        List<GameLogInput>? logInputs = recorder is null ? null : [];
        List<GamePipeInput>? pipeInputs = null;
        while (true)
        {
            var currentLog = Volatile.Read(ref log);
            var saveLoads = currentLog?.ReadNew(logInputs is null ? null : logInputs.Add) ?? [];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(stopped, this);
                // The first full message may have installed the log while this frame was starting.
                if (!ReferenceEquals(currentLog, log))
                    continue;

                foreach (var saveLoad in saveLoads)
                    SaveLoads.Append(saveLoad);
                PublishFrame(receiver!.State, currentLog?.Parser ?? frameLog);
                if (pendingPipe is { Count: > 0 })
                {
                    pipeInputs = pendingPipe;
                    pendingPipe = [];
                }
                break;
            }
        }

        if (pipeInputs is not null || logInputs is { Count: > 0 })
            recorder!.AppendData(ModuleName, GameReplayData.EncodeFrame(pipeInputs ?? [], logInputs ?? []));
    }

    public ReadOnlyMemory<byte> CaptureKeyframe()
    {
        PublishedFrame snapshot;
        GameLogParser parser;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            // The log parser advances only in SynchronizeFrame, never in a live receive callback.
            snapshot = FrameSnapshot;
            parser = frameLog;
        }
        return GameInputKeyframe.Encode(snapshot.Connection, snapshot.Frame, parser);
    }

    public void AcceptReplayInput(ReadOnlyMemory<byte> data)
    {
        lock (gate)
        {
            RequireReplayDecoder();
            if (!hasReplayKeyframe || pendingReplay is not null)
                throw new InvalidDataException("GameInput replay requires an initial keyframe and at most one input per frame.");
            pendingReplay = GameReplayData.DecodeFrame(data);
        }
    }

    public void RestoreReplayKeyframe(long frameNumber, ReadOnlyMemory<byte> data)
    {
        lock (gate)
        {
            var decoder = RequireReplayDecoder();
            if (data.IsEmpty || pendingReplay is not null)
                throw new InvalidDataException("GameInput replay requires a complete keyframe at a frame boundary.");

            var checkpoint = GameInputKeyframe.Decode(data);
            if (hasReplayKeyframe)
            {
                var differences = new List<string>();
                var snapshot = FrameSnapshot;
                if (snapshot.Connection != checkpoint.Connection) differences.Add("连接状态");
                if (!GameInputKeyframe.EqualState(snapshot.Frame, checkpoint.State)) differences.Add("游戏状态");
                if (!frameLog.EncodeConfiguration().AsSpan().SequenceEqual(checkpoint.Parser.EncodeConfiguration()))
                    differences.Add("日志资料");
                if (!frameLog.EncodeProgress().AsSpan().SequenceEqual(checkpoint.Parser.EncodeProgress()))
                    differences.Add("日志解析进度");
                if (differences.Count == 0)
                    return;

                var categories = string.Join("、", differences);
                Console.Error.WriteLine($"警告：{ModuleName} 第 {frameNumber} 帧关键帧存在差异：{categories}。");
                logger?.Write(DiagnosticLevel.Warning, "Replay keyframe {Frame} differed in {Categories}", frameNumber, categories);
            }

            hasReplayKeyframe = true;
            connection = checkpoint.Connection;
            decoder.Restore(checkpoint.State);
            frameLog = checkpoint.Parser;
            Volatile.Write(ref publishedFrame, CopyFrame(checkpoint.State, frameLog));
        }
    }

    private void SynchronizeReplayFrame(GameStateDecoder decoder)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            if (!hasReplayKeyframe)
                throw new InvalidDataException("GameInput replay requires an initial keyframe.");
            var inputs = pendingReplay;
            pendingReplay = null;

            var parser = frameLog;
            if (inputs is not null)
            {
                foreach (var item in inputs.Pipe)
                    ReplayPipeInput(decoder, item);
                foreach (var item in inputs.Log)
                {
                    if (item.Kind == GameLogInputKind.Reset)
                        parser = new();
                    else if (parser.Parse(item.Line!) is { } saveLoad && item.Kind == GameLogInputKind.NewLine)
                        SaveLoads.Append(saveLoad);
                }
            }

            PublishFrame(decoder.State, parser);
        }
    }

    private GameStateDecoder RequireReplayDecoder()
    {
        ObjectDisposedException.ThrowIf(stopped, this);
        return replayDecoder ?? throw new InvalidOperationException("The game input session is live.");
    }

    private void ReplayPipeInput(GameStateDecoder decoder, GamePipeInput item)
    {
        switch (item.Kind)
        {
            case GamePipeInputKind.Connected when !connection.Connected:
                OnConnected();
                break;
            case GamePipeInputKind.Message when connection.Connected && item.Message.Length <= GamePipeMessage.MaxMessageSize:
                var message = GamePipeMessage.Parse(item.Message);
                Append(decoder.Commit(decoder.DecodeAndValidate(message)));
                break;
            case GamePipeInputKind.Disconnected when connection.Connected:
                decoder.Reset();
                OnDisconnected();
                break;
            default:
                throw new InvalidDataException("Invalid pipe input for the current GameInput connection.");
        }
    }

    private PublishedFrame CopyFrame(GameState? state, GameLogParser parser) =>
        new(connection, state is null ? null : new GameInputFrame(state, parser.Snapshot()));

    private void PublishFrame(GameState? state, GameLogParser parser)
    {
        var snapshot = CopyFrame(state, parser);
        Fines.Publish();
        Tolls.Publish();
        BeforePublishingFerries();
        Ferries.Publish();
        Trains.Publish();
        JobCancellations.Publish();
        JobDeliveries.Publish();
        SaveLoads.Publish();
        Reconnects.Publish();
        frameLog = parser;
        // Readers keep seeing the previous snapshot until the frame and its events are ready.
        Volatile.Write(ref publishedFrame, snapshot);
    }

    private void OnConnected()
    {
        if (connection.EverConnected)
            Reconnects.Append(new());
        connection = new(true, true);
        pendingPipe?.Add(new(GamePipeInputKind.Connected));
    }

    private void OnDisconnected()
    {
        connection = connection with { Connected = false };
        pendingPipe?.Add(new(GamePipeInputKind.Disconnected));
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
                Volatile.Write(ref publishedFrame, new(default, null));
                frameLog = new();
                pendingPipe = null;
                pendingReplay = null;
                replayDecoder?.Reset();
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

    internal sealed class PublishedFrame(GameConnection connection, GameInputFrame? frame)
    {
        internal GameConnection Connection { get; } = connection;
        internal GameInputFrame? Frame { get; } = frame;
        internal bool IsGameAvailable { get; } = frame is not null;
    }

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
