using System.Runtime.CompilerServices;

namespace LinkEts2Nav.Input;

// The probe executes one scenario at a time, with separate receiver and frame threads.
internal static class ReceiverObservations
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "decoder")]
    private static extern ref GameStateDecoder Decoder(GameInputSession session);

    internal static GameState? DynamicState(this GameInputSession session) => Decoder(session).State;

    internal static Action? Copying;
    internal static Action? Publishing;
    internal static Action<byte>? Processing;
    internal static Action<byte>? Decoding;
    internal static Action? Committing;
    internal static Action? Reading;
    internal static Action<byte>? MessageEnqueued;
    internal static Action? Connected;
    internal static Action? Disconnected;
    internal static Action<GamePipeInputKind>? Enqueuing;
    internal static Action? TakingBatch;
    internal static Action? WaitingForReceiver;

    internal static void Enqueued(GamePipeInput input)
    {
        switch (input.Kind)
        {
            case GamePipeInputKind.Connected: Connected?.Invoke(); break;
            case GamePipeInputKind.Message when input.Message.Length >= 2: MessageEnqueued?.Invoke(input.Message.Span[1]); break;
            case GamePipeInputKind.Disconnected: Disconnected?.Invoke(); break;
        }
    }
}
