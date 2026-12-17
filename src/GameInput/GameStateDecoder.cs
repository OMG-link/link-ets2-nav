using System.Buffers.Binary;
using System.Text;

namespace LinkEts2Nav.Input;

internal readonly record struct Reported<T>(bool Known, T Value);
internal readonly record struct GamePlacement(double X, double Y, double Z, float Heading);
internal readonly record struct GameTelemetry(ulong SimulationTime, bool Paused,
    Reported<GamePlacement?> Placement, Reported<float?> Speed);

internal readonly record struct GameRouteNode(ulong Uid, float RemainingMeters, float RemainingSeconds);
internal readonly record struct GameLightId(ulong PrefabUid, uint Id);
internal readonly record struct GameLight(GameLightId? Identity,
    float X, float Y, float Z, float Qx, float Qy, float Qz, float Qw, uint State, float TimeRemaining);
internal sealed record GameState(GameTelemetry Telemetry, Reported<string?> Truck,
    Reported<IReadOnlyList<GameRouteNode>?> Route, Reported<IReadOnlyList<GameLight>?> Lights);
internal readonly record struct GameFine(ulong SimulationTime, long Amount, string Offence, GameTelemetry Telemetry);

internal sealed class GameStateDecoder
{
    private const byte Telemetry = 1, Truck = 2, Route = 4, Lights = 8;
    private const byte Groups = Telemetry | Truck | Route | Lights;
    private const byte Lists = Route | Lights;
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

            var groups = reader.Byte();
            if ((groups & Telemetry) == 0 || (groups & ~Groups) != 0)
                throw new InvalidDataException("Invalid full game state group mask.");
            var full = ReadState(ref reader, new(default, default, default, default), groups, 0, full: true);
            reader.ExpectEnd();
            State = full;
            return null;
        }

        switch (message.Type)
        {
            case 0x11:
                var groups = reader.Byte();
                if (groups == 0 || (groups & ~Groups) != 0)
                    throw new InvalidDataException("Invalid game state update group mask.");
                var partial = reader.Byte();
                if ((partial & ~Lists) != 0 || (partial & ~groups) != 0)
                    throw new InvalidDataException("Invalid game state list update mask.");
                var updated = ReadState(ref reader, State, groups, partial, full: false);
                reader.ExpectEnd();
                State = updated;
                return null;
            case 0x20:
                var fine = new GameFine(reader.ULong(), unchecked((long)reader.ULong()),
                    reader.Text(false)!, reader.ReadTelemetry(default, full: true));
                reader.ExpectEnd();
                return fine;
            case 0x10:
                throw new InvalidDataException("A full game state was already received on this connection.");
            default:
                throw new InvalidDataException($"Unsupported game state message type: {message.Type}.");
        }
    }

    private static GameState ReadState(ref Reader reader, GameState previous, byte groups, byte partial, bool full)
    {
        var telemetry = (groups & Telemetry) != 0 ? reader.ReadTelemetry(previous.Telemetry, full) : previous.Telemetry;
        var truck = (groups & Truck) != 0 ? new(true, reader.Text(true)) : previous.Truck;
        var route = previous.Route;
        var lights = previous.Lights;
        if ((groups & Route) != 0)
            route = new(true, (partial & Route) != 0 ? reader.RemoveRoutePrefix(route.Value) : reader.ReadRoute());
        if ((groups & Lights) != 0)
            lights = new(true, (partial & Lights) != 0 ? reader.PatchLights(lights.Value) : reader.ReadLights());
        return new(telemetry, truck, route, lights);
    }

    private ref struct Reader
    {
        private const ushort Missing = 0x8000;
        private ReadOnlySpan<byte> remaining;

        internal Reader(ReadOnlySpan<byte> bytes) => remaining = bytes;

        internal byte Byte() => Take(1)[0];
        private ushort UShort() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        private uint UInt() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ulong ULong() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        private float Single() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        private double Double() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

        internal GameTelemetry ReadTelemetry(GameTelemetry previous, bool full)
        {
            var count = UShort();
            if (count == 0 || count > 4)
                throw new InvalidDataException("Invalid game telemetry field count.");

            var result = previous;
            var seen = 0;
            for (var i = 0; i < count; i++)
            {
                var tag = UShort();
                var missing = (tag & Missing) != 0;
                var id = tag & ~Missing;
                if (id is < 1 or > 4 || (missing && id <= 2))
                    throw new InvalidDataException("Invalid game telemetry field identifier.");
                var bit = 1 << (id - 1);
                if ((seen & bit) != 0)
                    throw new InvalidDataException("Duplicate game telemetry field.");
                seen |= bit;
                result = id switch
                {
                    1 => result with { SimulationTime = ULong() },
                    2 => result with { Paused = ReadPaused() },
                    3 => result with { Placement = new(true, missing ? null : new(Double(), Double(), Double(), Single())) },
                    4 => result with { Speed = new(true, missing ? null : Single()) },
                    _ => throw new InvalidDataException("Invalid game telemetry field identifier.")
                };
            }
            if (full && (seen & 3) != 3)
                throw new InvalidDataException("Full game telemetry is missing required fields.");
            return result;
        }

        private bool ReadPaused() => Byte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("Invalid game telemetry pause flag.")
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

        internal IReadOnlyList<GameRouteNode>? ReadRoute()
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

        internal IReadOnlyList<GameRouteNode> RemoveRoutePrefix(IReadOnlyList<GameRouteNode>? previous)
        {
            var count = UShort();
            if (previous is null || count == 0 || count >= previous.Count)
                throw new InvalidDataException("Invalid game route prefix removal.");
            var route = new GameRouteNode[previous.Count - count];
            for (var i = 0; i < route.Length; i++)
                route[i] = previous[i + count];
            return Array.AsReadOnly(route);
        }

        internal IReadOnlyList<GameLight>? ReadLights()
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

        internal IReadOnlyList<GameLight> PatchLights(IReadOnlyList<GameLight>? previous)
        {
            var count = UShort();
            if (previous is null || count == 0 || count > previous.Count)
                throw new InvalidDataException("Invalid game light patch count.");

            Require(count * 10);
            var lights = previous.ToArray();
            var seen = new bool[lights.Length];
            for (var i = 0; i < count; i++)
            {
                var index = UShort();
                if (index >= lights.Length || seen[index])
                    throw new InvalidDataException("Invalid or duplicate game light patch index.");
                seen[index] = true;
                lights[index] = lights[index] with { State = UInt(), TimeRemaining = Single() };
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