using System.Runtime.Versioning;

namespace LinkEts2Nav.Input;

internal sealed partial class GameInputFrame
{
    internal static Action? Copying;
    partial void DuringCopy() => Copying?.Invoke();
}

[SupportedOSPlatform("windows")]
public sealed partial class GameInputSession
{
    internal static Action? Publishing;
    internal static Action<byte>? Processing;
    internal GameState? DynamicState => decoder.State;

    partial void BeforePublishingFerries() => Publishing?.Invoke();
    partial void BeforeProcessingMessage(GamePipeMessage message) => Processing?.Invoke(message.Type);
}

[SupportedOSPlatform("windows")]
internal sealed partial class LiveGameInputSource
{
    internal static Action<byte>? MessageEnqueued;
    internal static Action? Connected;
    internal static Action? Disconnected;
    internal static Action<GamePipeInputKind>? Enqueuing;
    internal static Action? TakingBatch;
    internal static Action? WaitingForReceiver;

    partial void BeforeEnqueue(GamePipeInput input) => Enqueuing?.Invoke(input.Kind);
    partial void AfterEnqueue(GamePipeInput input)
    {
        switch (input.Kind)
        {
            case GamePipeInputKind.Connected: Connected?.Invoke(); break;
            case GamePipeInputKind.Message when input.Message.Length >= 2: MessageEnqueued?.Invoke(input.Message.Span[1]); break;
            case GamePipeInputKind.Disconnected: Disconnected?.Invoke(); break;
        }
    }

    partial void BeforeTakingBatch() => TakingBatch?.Invoke();
    partial void BeforeWaitingForReceiver() => WaitingForReceiver?.Invoke();
}

[SupportedOSPlatform("windows")]
internal sealed partial class GameLogTail
{
    internal static Action? Reading;
    partial void BeforeReading() => Reading?.Invoke();
}

internal sealed partial class GameStateDecoder
{
    internal static Action<byte>? Decoding;
    internal static Action? Committing;
    partial void BeforeDecoding(byte type) => Decoding?.Invoke(type);
    partial void BeforeCommit() => Committing?.Invoke();
}
