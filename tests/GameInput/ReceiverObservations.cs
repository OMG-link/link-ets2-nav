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
    internal static Action? WaitingForReceiver;
    internal static Action<GameInputSession, ReadOnlyMemory<byte>>? SubmittedInputs;

    partial void BeforePublishingFerries() => Publishing?.Invoke();
    partial void BeforeWaitingForReceiver() => WaitingForReceiver?.Invoke();
    partial void AfterSubmittingInputs(ReadOnlyMemory<byte> data) => SubmittedInputs?.Invoke(this, data);
}

[SupportedOSPlatform("windows")]
internal sealed partial class GameStateReceiver
{
    internal static Action<byte>? Validated;
    internal static Action<byte, GameState?>? Committed;
    internal static Action? Connected;
    internal static Action? Disconnecting;
    internal static Action? Disconnected;

    partial void AfterValidation(GamePipeMessage message) => Validated?.Invoke(message.Type);
    partial void AfterCommit(GamePipeMessage message) => Committed?.Invoke(message.Type, State);
    partial void AfterConnect() => Connected?.Invoke();
    partial void BeforeDisconnectLock() => Disconnecting?.Invoke();
    partial void AfterDisconnect() => Disconnected?.Invoke();
}
