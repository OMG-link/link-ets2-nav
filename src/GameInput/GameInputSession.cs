using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Shared;
using System.Runtime.Versioning;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace LinkEts2Nav.Input;

public interface IGameAvailability
{
    bool GetGameAvailability();
}

public interface IOfficialMapSourceProvider
{
    MapSource? GetOfficialMapSource();
}

[SupportedOSPlatform("windows")]
public sealed partial class GameInputSession : IGameAvailability, IOfficialMapSourceProvider
{
    public const string ModuleName = "GameInput";
    private const int EventCapacity = 1024;

    private readonly object gate = new();
    private readonly GameStateReceiver? receiver;
    private readonly Task receiving = Task.CompletedTask;
    private readonly IReplayAppender recorder;
    private readonly IModuleLogger logger;
    private readonly Action<string, int, int> reportArchiveMismatch;
    private readonly GameStateDecoder? replayDecoder;
    private List<GamePipeInput> pendingPipe = [];
    private GameReplayFrame? pendingReplay;
    private bool hasReplayKeyframe;
    private PublishedFrame publishedFrame = new(default, null);
    private GameLogTail? log;
    private GameLogParser frameLog = new();
    private GameConnection connection;
    private bool stopped;

    public static GameInputSession Start(CancellationToken stopping, Action<Exception> reportException,
        Action<Action> onStop, IReplayAppender recorder, IModuleLoggerRegistry diagnostics) =>
        new(stopping, reportException, onStop, recorder, diagnostics);

    public static GameInputSession StartReplay(Action<Action> onStop, IReplayAppender recorder, IModuleLoggerRegistry diagnostics)
    {
        ArgumentNullException.ThrowIfNull(onStop);
        var session = new GameInputSession(recorder, diagnostics, replay: true);
        onStop(session.Stop);
        return session;
    }

    private GameInputSession(IReplayAppender recorder, IModuleLoggerRegistry diagnostics, bool replay)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(diagnostics);
        this.recorder = recorder;
        logger = diagnostics.Register(ModuleName);
        reportArchiveMismatch = (pool, reported, retained) => logger.Write(DiagnosticLevel.Warning,
            "官方归档池 {Pool} 数量不符：游戏报告 {Reported} 个，实际保留 {Retained} 个。", pool, reported, retained);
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
        Action<Action> onStop, IReplayAppender recorder, IModuleLoggerRegistry diagnostics, string pipeName = "LinkEts2Nav.Game")
        : this(recorder, diagnostics, replay: false)
    {
        receiver = new(new GamePipeReceiver(pipeName), gate);
        GameLogTail? preparedLog = null;
        receiving = receiver.RunAsync(OnConnected, OnDisconnected, (message, gameEvent) =>
        {
            if (preparedLog is not null)
            {
                Volatile.Write(ref log, preparedLog);
                preparedLog = null;
            }
            pendingPipe.Add(new(GamePipeInputKind.Message, message.Raw));
            Append(gameEvent);
        }, stopping, reportException, state =>
        {
            // Capture the existing end of the log at the first usable full message, before taking the frame lock.
            if (log is null && state.Game?.UserDirectory is { Length: > 0 } directory)
                preparedLog = new(directory, reportArchiveMismatch);
        });
        onStop(Stop);
    }

    internal PublishedFrame FrameSnapshot => Volatile.Read(ref publishedFrame);
    internal GameInputFrame? Frame => FrameSnapshot.Frame;
    internal bool IsGameAvailable => FrameSnapshot.IsGameAvailable;
    public bool GetGameAvailability() => IsGameAvailable;
    public MapSource? GetOfficialMapSource() => FrameSnapshot.OfficialMapSource;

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
        var (pipeInputs, logInputs) = replayDecoder is not null
            ? SynchronizeReplayFrame(replayDecoder) : SynchronizeLiveFrame();
        if (pipeInputs.Count != 0 || logInputs.Count != 0)
        {
            var data = GameReplayData.EncodeFrame(pipeInputs, logInputs);
            recorder.AppendData(ModuleName, data);
        }
    }

    private (IReadOnlyList<GamePipeInput> Pipe, IReadOnlyList<GameLogInput> Log) SynchronizeLiveFrame()
    {
        List<GameLogInput> logInputs = [];
        var recordLogInput = logInputs.Add;
        while (true)
        {
            var currentLog = Volatile.Read(ref log);
            var saveLoads = currentLog?.ReadNew(recordLogInput) ?? [];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(stopped, this);
                // The first full message may have installed the log while this frame was starting.
                if (!ReferenceEquals(currentLog, log))
                    continue;

                foreach (var saveLoad in saveLoads)
                    SaveLoads.Append(saveLoad);
                PublishFrame(receiver!.State, currentLog?.Parser ?? frameLog);
                var pipeInputs = pendingPipe;
                if (pipeInputs.Count != 0)
                    pendingPipe = [];
                else
                    return ([], logInputs);
                return (pipeInputs, logInputs);
            }
        }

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
                if (!frameLog.EncodeProgress(checkpoint.HasArchiveChecks).AsSpan()
                    .SequenceEqual(checkpoint.Parser.EncodeProgress(checkpoint.HasArchiveChecks)))
                    differences.Add("日志解析进度");
                if (differences.Count == 0)
                    return;

                var categories = string.Join("、", differences);
                logger.Write(DiagnosticLevel.Warning, "第 {Frame} 帧关键帧存在差异：{Categories}。", frameNumber, categories);
                if (!checkpoint.HasArchiveChecks)
                    checkpoint.Parser.PreserveArchiveChecks(frameLog);
            }

            hasReplayKeyframe = true;
            connection = checkpoint.Connection;
            decoder.Restore(checkpoint.State);
            frameLog = checkpoint.Parser;
            Volatile.Write(ref publishedFrame, CopyFrame(checkpoint.State, frameLog));
        }
    }

    private (IReadOnlyList<GamePipeInput> Pipe, IReadOnlyList<GameLogInput> Log) SynchronizeReplayFrame(GameStateDecoder decoder)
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
                    else if (parser.Parse(item.Line!, reportArchiveMismatch) is { } saveLoad &&
                        item.Kind == GameLogInputKind.NewLine)
                        SaveLoads.Append(saveLoad);
                }
            }

            PublishFrame(decoder.State, parser);
            return inputs is null ? ([], []) : (inputs.Pipe, inputs.Log);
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

    private PublishedFrame CopyFrame(GameState? state, GameLogParser parser)
    {
        if (state is null)
            return new(connection, null);

        var config = parser.Snapshot();
        MapSource? source = null;
        if (parser.OfficialMapReady && config.Map.Value is { } map && config.OfficialArchives.Value is { } archives)
            source = (map.Path, map.ExtraSectorSources, Array.AsReadOnly(archives.Select(archive => archive.Path).ToArray()));
        return new(connection, new(state, config), source);
    }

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
        if (replayDecoder is null)
            pendingPipe.Add(new(GamePipeInputKind.Connected));
    }

    private void OnDisconnected()
    {
        connection = connection with { Connected = false };
        if (replayDecoder is null)
            pendingPipe.Add(new(GamePipeInputKind.Disconnected));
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
                pendingPipe.Clear();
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

    internal sealed class PublishedFrame(GameConnection connection, GameInputFrame? frame, MapSource? officialMapSource = null)
    {
        internal GameConnection Connection { get; } = connection;
        internal GameInputFrame? Frame { get; } = frame;
        internal bool IsGameAvailable { get; } = frame is not null;
        internal MapSource? OfficialMapSource { get; } = officialMapSource;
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
