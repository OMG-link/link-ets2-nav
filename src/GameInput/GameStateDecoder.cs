using System.Buffers.Binary;
using System.Text;

namespace LinkEts2Nav.Input;

internal enum TelemetryStatus : byte { Paused, Waiting, Sampled }

internal readonly record struct GameTelemetry(
    TelemetryStatus Status, ulong SimulationTime = 0, double X = 0, double Y = 0, double Z = 0,
    float Heading = 0, float Speed = 0);

internal readonly record struct GameRouteNode(ulong Uid, float RemainingMeters, float RemainingSeconds);
internal readonly record struct GameLightId(ulong PrefabUid, uint Id);
internal readonly record struct GameLight(GameLightId? Identity,
    float X, float Y, float Z, float Qx, float Qy, float Qz, float Qw, uint State, float TimeRemaining);
internal sealed record GameState(
    GameTelemetry Telemetry, string? Truck, IReadOnlyList<GameRouteNode>? Route, IReadOnlyList<GameLight>? Lights);
internal readonly record struct GameFine(ulong SimulationTime, long Amount, string Offence, GameTelemetry Telemetry);

internal sealed class GameStateDecoder
{
    private const byte All = 0x0F;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal GameState? State { get; private set; }

    internal void Reset() => State = null;

    internal GameFine? Apply(GamePipeMessage message)
    {
        var reader = new Reader(message.Payload.Span);
        if (State is null)
        {
            if (message.Type != 0x10)
                throw new InvalidDataException("The first game message must be a full state.");

            var state = ReadState(ref reader, new(default, null, null, null), All);
            reader.ExpectEnd();
            State = state;
            return null;
        }

        switch (message.Type)
        {
            case 0x11:
                var mask = reader.Byte();
                if (mask == 0 || (mask & ~All) != 0)
                    throw new InvalidDataException("Invalid game state update mask.");
                var updated = ReadState(ref reader, State, mask);
                reader.ExpectEnd();
                State = updated;
                return null;
            case 0x20:
                var fine = new GameFine(reader.ULong(), unchecked((long)reader.ULong()),
                    reader.Text(false)!, reader.Telemetry());
                reader.ExpectEnd();
                return fine;
            case 0x10:
                throw new InvalidDataException("A full game state was already received on this connection.");
            default:
                throw new InvalidDataException($"Unsupported game state message type: {message.Type}.");
        }
    }

    private static GameState ReadState(ref Reader reader, GameState previous, byte mask) => new(
        (mask & 1) != 0 ? reader.Telemetry() : previous.Telemetry,
        (mask & 2) != 0 ? reader.Text(true) : previous.Truck,
        (mask & 4) != 0 ? reader.Route() : previous.Route,
        (mask & 8) != 0 ? reader.Lights() : previous.Lights);

    private ref struct Reader
    {
        private ReadOnlySpan<byte> remaining;

        internal Reader(ReadOnlySpan<byte> bytes) => remaining = bytes;

        internal byte Byte() => Take(1)[0];
        private ushort UShort() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        private uint UInt() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ulong ULong() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        private float Single() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        private double Double() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

        internal GameTelemetry Telemetry() => Byte() switch
        {
            0 => new(TelemetryStatus.Paused),
            1 => new(TelemetryStatus.Waiting),
            2 => new(TelemetryStatus.Sampled, ULong(), Double(), Double(), Double(), Single(), Single()),
            _ => throw new InvalidDataException("Invalid game telemetry status.")
        };

        internal string? Text(bool nullable)
        {
            var length = UShort();
            if (nullable && length == ushort.MaxValue)
                return null;

            try { return Utf8.GetString(Take(length)); }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException("Invalid UTF-8 in a game message.", error);
            }
        }

        internal IReadOnlyList<GameRouteNode>? Route()
        {
            var count = UShort();
            if (count == ushort.MaxValue)
                return null;
            Require(count * 16);
            var route = new GameRouteNode[count];
            for (var i = 0; i < route.Length; i++)
                route[i] = new(ULong(), Single(), Single());
            return Array.AsReadOnly(route);
        }

        internal IReadOnlyList<GameLight>? Lights()
        {
            var count = UShort();
            if (count == ushort.MaxValue)
                return null;
            Require(count * 37);
            var lights = new GameLight[count];
            for (var i = 0; i < lights.Length; i++)
            {
                GameLightId? identity = Byte() switch
                {
                    0 => null,
                    1 => new(ULong(), UInt()),
                    _ => throw new InvalidDataException("Invalid game light identity flag.")
                };
                lights[i] = new(identity, Single(), Single(), Single(), Single(), Single(), Single(),
                    Single(), UInt(), Single());
            }
            return Array.AsReadOnly(lights);
        }

        internal void ExpectEnd()
        {
            if (!remaining.IsEmpty)
                throw new InvalidDataException("Unexpected trailing bytes in a game message.");
        }

        private void Require(int length)
        {
            if (length > remaining.Length)
                throw new InvalidDataException("Game message ended before its fields were complete.");
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            Require(length);
            var value = remaining[..length];
            remaining = remaining[length..];
            return value;
        }
    }
}
