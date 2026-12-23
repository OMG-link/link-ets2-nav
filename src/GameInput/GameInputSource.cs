using System.Runtime.Versioning;

namespace LinkEts2Nav.Input;

internal interface IGameInputSource
{
    IReadOnlyList<GamePipeInput> TakePipeInputs();
    IReadOnlyList<GameLogInput> TakeLogInputs();
}

[SupportedOSPlatform("windows")]
internal sealed partial class LiveGameInputSource(string pipeName) : IGameInputSource
{
    private readonly object gate = new();
    private List<GamePipeInput> pending = [];
    private CancellationTokenSource? cancellation;
    private Task receiving = Task.CompletedTask;
    private bool inspectedFirstSnapshot;
    private string? userDirectory;
    private GameLogTail? log;

    internal void Start(CancellationToken stopping, Action<Exception> reportException)
    {
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        receiving = new GamePipeReceiver(pipeName).RunAsync(
            () => Enqueue(new(GamePipeInputKind.Connected)),
            () => Enqueue(new(GamePipeInputKind.Disconnected)),
            raw => Enqueue(new(GamePipeInputKind.Message, raw)), cancellation.Token, reportException);
    }

    private void Enqueue(GamePipeInput input)
    {
        BeforeEnqueue(input);
        lock (gate) pending.Add(input);
        AfterEnqueue(input);
    }

    public IReadOnlyList<GamePipeInput> TakePipeInputs()
    {
        List<GamePipeInput> batch;
        lock (gate)
        {
            BeforeTakingBatch();
            if (pending.Count == 0)
                return [];
            batch = pending;
            pending = [];
        }

        if (!inspectedFirstSnapshot)
        {
            foreach (var input in batch)
            {
                if (input.Kind != GamePipeInputKind.Message || input.Message.Span is not [3, 0x10, ..])
                    continue;

                inspectedFirstSnapshot = true;
                var snapshot = (GameStateSnapshot)new GameStateDecoder()
                    .DecodeAndValidate(GamePipeMessage.Parse(input.Message));
                userDirectory = snapshot.Value.Game?.UserDirectory;
                break;
            }
        }
        return batch;
    }

    public IReadOnlyList<GameLogInput> TakeLogInputs()
    {
        if (log is null && userDirectory is { Length: > 0 } directory)
            log = new(directory);
        return log?.ReadNew() ?? [];
    }

    internal void Stop()
    {
        cancellation?.Cancel();
        try
        {
            BeforeWaitingForReceiver();
            receiving.GetAwaiter().GetResult();
        }
        finally
        {
            cancellation?.Dispose();
            lock (gate) pending.Clear();
            log = null;
        }
    }

    partial void BeforeEnqueue(GamePipeInput input);
    partial void AfterEnqueue(GamePipeInput input);
    partial void BeforeTakingBatch();
    partial void BeforeWaitingForReceiver();
}

internal sealed class ReplayGameInputSource : IGameInputSource
{
    private GameReplayFrame? pending;
    internal bool HasKeyframe { get; set; }

    internal void Accept(ReadOnlyMemory<byte> data)
    {
        RequireFrameBoundary();
        pending = GameReplayData.DecodeFrame(data);
    }

    internal void RequireFrameBoundary()
    {
        RequireKeyframe();
        if (pending is not null)
            throw new InvalidDataException("GameInput already has input to consume for this frame.");
    }

    private void RequireKeyframe()
    {
        if (!HasKeyframe)
            throw new InvalidDataException("GameInput replay requires an initial keyframe.");
    }

    public IReadOnlyList<GamePipeInput> TakePipeInputs()
    {
        RequireKeyframe();
        return pending?.Pipe ?? [];
    }

    public IReadOnlyList<GameLogInput> TakeLogInputs()
    {
        RequireKeyframe();
        var log = pending?.Log ?? [];
        pending = null;
        return log;
    }

    internal void Clear() => pending = null;
}
