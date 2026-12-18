using System.Runtime.Versioning;

namespace LinkEts2Nav.Input;

[SupportedOSPlatform("windows")]
internal sealed partial class GameStateReceiver(GamePipeReceiver pipe, object? synchronization = null)
{
    private readonly GameStateDecoder decoder = new();
    private readonly object gate = synchronization ?? new();

    internal GameState? State => decoder.State;

    internal Task RunAsync(Action connected, Action disconnected, Action<GamePipeMessage, GameEvent?> accepted,
        CancellationToken stopping, Action<Exception> reportException) =>
        pipe.RunAsync(() =>
        {
            lock (gate) connected();
        }, () =>
        {
            BeforeDisconnectLock();
            lock (gate)
            {
                decoder.Reset();
                disconnected();
            }
            AfterDisconnect();
        }, message =>
        {
            var decoded = decoder.DecodeAndValidate(message);
            AfterValidation(message);
            lock (gate)
            {
                var gameEvent = decoder.Commit(decoded);
                accepted(message, gameEvent);
            }
            AfterCommit(message);
        }, stopping, reportException);

    partial void AfterValidation(GamePipeMessage message);
    partial void AfterCommit(GamePipeMessage message);
    partial void BeforeDisconnectLock();
    partial void AfterDisconnect();
}
