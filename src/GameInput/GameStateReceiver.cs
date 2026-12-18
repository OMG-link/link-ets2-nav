using System.Runtime.Versioning;

namespace LinkEts2Nav.Input;

[SupportedOSPlatform("windows")]
internal sealed class GameStateReceiver(GamePipeReceiver pipe)
{
    private readonly GameStateDecoder decoder = new();

    internal GameState? State => decoder.State;

    internal Task RunAsync(Action connected, Action disconnected, Action<GamePipeMessage, GameEvent?> accepted,
        CancellationToken stopping, Action<Exception> reportException) =>
        pipe.RunAsync(connected, () =>
        {
            decoder.Reset();
            disconnected();
        }, message =>
        {
            var decoded = decoder.DecodeAndValidate(message);
            var gameEvent = decoder.Commit(decoded);
            accepted(message, gameEvent);
        }, stopping, reportException);
}
