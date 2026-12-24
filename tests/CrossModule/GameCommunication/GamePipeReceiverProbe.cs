using System.Runtime.CompilerServices;

namespace LinkEts2Nav.Input;

internal static class GamePipeReceiverProbe
{
    internal static Action<int>? IncompleteMessageRead;

    // Type 00 belongs to the framing harness. Preserve its exact bytes for the separate
    // first-message check in GameStateDecoder, without making it a valid application type.
    internal static GamePipeMessage Parse(ReadOnlyMemory<byte> raw) =>
        raw.Span is [3, 0, ..] ? TransportMessage(raw) : GamePipeMessage.Parse(raw);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern GamePipeMessage TransportMessage(ReadOnlyMemory<byte> raw);
}
