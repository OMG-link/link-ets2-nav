using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Text;

namespace LinkEts2Nav.Input;

internal readonly record struct Reported<T>(bool Known, T Value);
internal readonly record struct GameVector(float X, float Y, float Z);
internal readonly record struct GameFloatPlacement(float X, float Y, float Z, float Heading, float Pitch, float Roll);
internal readonly record struct GamePlacement(double X, double Y, double Z, float Heading, float Pitch, float Roll);
internal readonly record struct GameChannelKey(ushort Id, byte Trailer = 0, uint Index = uint.MaxValue);
internal readonly record struct GameAttributeKey(byte Id, uint Index = uint.MaxValue);
internal sealed record GameConfiguration(IReadOnlyDictionary<GameAttributeKey, object> Attributes);
internal readonly record struct GameTelemetry(ulong SimulationTime, bool Paused, ulong PausedSimulationTime,
    ulong RenderTime, IReadOnlyDictionary<GameChannelKey, object?>? Channels)
{
    internal Reported<T?> Channel<T>(GameChannelKey key) where T : struct =>
        Channels is not null && Channels.TryGetValue(key, out var value)
            ? new(true, (T?)value) : default;

    public Reported<GamePlacement?> Placement => Channel<GamePlacement>(new(3));
    public Reported<float?> Speed => Channel<float>(new(4));
}

internal readonly record struct GameRouteNode(ulong Uid, float RemainingMeters, float RemainingSeconds);
internal readonly record struct GameLightId(ulong PrefabUid, uint Id);
internal readonly record struct GameLight(GameLightId? Identity,
    float X, float Y, float Z, float Qx, float Qy, float Qz, float Qw, uint State, float TimeRemaining);
internal sealed record GameInformation(string Id, string Version, string Executable, string Installation,
    string UserDirectory, string PluginVersion, uint SdkVersion, uint GameTelemetryVersion);
internal sealed record GameState(GameTelemetry Telemetry, IReadOnlyDictionary<byte, GameConfiguration?>? Vehicles,
    Reported<IReadOnlyList<GameRouteNode>?> Route, Reported<IReadOnlyList<GameLight>?> Lights,
    GameInformation? Game, Reported<GameConfiguration?> Job);
internal abstract record GameEvent(ulong SimulationTime, GameTelemetry Telemetry);
internal sealed record GameFine(ulong SimulationTime, long Amount, string Offence, GameTelemetry Telemetry)
    : GameEvent(SimulationTime, Telemetry);
internal sealed record GameToll(ulong SimulationTime, long Amount, GameTelemetry Telemetry)
    : GameEvent(SimulationTime, Telemetry);
internal sealed record GameFerry(ulong SimulationTime, long Amount, string SourceId, string TargetId,
    string SourceName, string TargetName, GameTelemetry Telemetry) : GameEvent(SimulationTime, Telemetry);
internal sealed record GameTrain(ulong SimulationTime, long Amount, string SourceId, string TargetId,
    string SourceName, string TargetName, GameTelemetry Telemetry) : GameEvent(SimulationTime, Telemetry);
internal sealed record GameJobCancelled(ulong SimulationTime, long Penalty, GameTelemetry Telemetry)
    : GameEvent(SimulationTime, Telemetry);
internal sealed record GameJobDelivered(ulong SimulationTime, long Revenue, int Experience, float CargoDamage,
    float DistanceKm, uint DeliveryTime, bool AutoParkUsed, bool AutoLoadUsed, GameTelemetry Telemetry)
    : GameEvent(SimulationTime, Telemetry);

internal sealed class GameStateDecoder
{
    private const byte Telemetry = 1, Vehicles = 2, Route = 4, Lights = 8, Game = 16, Job = 32;
    private const byte Groups = Telemetry | Vehicles | Route | Lights | Game | Job;
    private const byte Lists = Route | Lights;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal GameState? State { get; private set; }

    internal void Reset() => State = null;

    internal GameEvent? Apply(GamePipeMessage message)
    {
        var reader = new Reader(message.Payload.Span);
        if (State is null)
        {
            if (message.Type != 0x10)
                throw new InvalidDataException("The first game message must be a full state.");

            var groups = reader.Byte();
            if ((groups & Telemetry) == 0 || (groups & ~Groups) != 0)
                throw new InvalidDataException("Invalid full game state group mask.");
            var full = ReadState(ref reader, new(default, null, default, default, null, default), groups, 0, full: true);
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
            case >= 0x20 and <= 0x25:
                var gameEvent = reader.ReadEvent(message.Type);
                reader.ExpectEnd();
                return gameEvent;
            case 0x10:
                throw new InvalidDataException("A full game state was already received on this connection.");
            default:
                throw new InvalidDataException($"Unsupported game state message type: {message.Type}.");
        }
    }

    private static GameState ReadState(ref Reader reader, GameState previous, byte groups, byte partial, bool full)
    {
        var telemetry = (groups & Telemetry) != 0 ? reader.ReadTelemetry(previous.Telemetry, full) : previous.Telemetry;
        var vehicles = (groups & Vehicles) != 0 ? reader.ReadVehicles() : previous.Vehicles;
        var route = previous.Route;
        var lights = previous.Lights;
        if ((groups & Route) != 0)
            route = new(true, (partial & Route) != 0 ? reader.RemoveRoutePrefix(route.Value) : reader.ReadRoute());
        if ((groups & Lights) != 0)
            lights = new(true, (partial & Lights) != 0 ? reader.PatchLights(lights.Value) : reader.ReadLights());
        var game = (groups & Game) != 0 ? reader.ReadGameInfo() : previous.Game;
        var job = (groups & Job) != 0 ? new(true, reader.ReadConfiguration(GameConfigScope.Job)) : previous.Job;
        return new(telemetry, vehicles, route, lights, game, job);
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
            if (count == 0 || count > GameProtocolFields.MaxTelemetryEntries)
                throw new InvalidDataException("Invalid game telemetry field count.");

            var result = previous;
            const int requiredMask = 0x33; // IDs 1, 2, 5, 6
            var required = 0;
            HashSet<GameChannelKey> seen = [];
            Dictionary<GameChannelKey, object?>? channels = null;
            for (var i = 0; i < count; i++)
            {
                var tag = UShort();
                var missing = (tag & Missing) != 0;
                var id = (ushort)(tag & ~Missing);
                if (id is 1 or 2 or 5 or 6)
                {
                    if (missing)
                        throw new InvalidDataException("Invalid game telemetry field identifier.");
                    var bit = 1 << (id - 1);
                    if ((required & bit) != 0)
                        throw new InvalidDataException("Duplicate game telemetry field.");
                    required |= bit;
                    result = id switch
                    {
                        1 => result with { SimulationTime = ULong() },
                        2 => result with { Paused = ReadFlag("Invalid game telemetry pause flag.") },
                        5 => result with { PausedSimulationTime = ULong() },
                        _ => result with { RenderTime = ULong() },
                    };
                    continue;
                }

                var field = GameProtocolFields.Channel(id);
                var trailer = field.Trailer ? Byte() : (byte)0;
                if (field.Trailer && trailer >= GameProtocolFields.Trailers)
                    throw new InvalidDataException("Invalid game telemetry trailer index.");
                var key = new GameChannelKey(id, trailer, ReadIndex(field.IndexCount));
                if (!seen.Add(key))
                    throw new InvalidDataException("Duplicate game telemetry field.");
                channels ??= previous.Channels is null ? [] : new(previous.Channels);
                channels[key] = missing ? null : Value(field.Type);
            }
            if (full && required != requiredMask)
                throw new InvalidDataException("Full game telemetry is missing required fields.");
            return channels is null ? result : result with { Channels = new ReadOnlyDictionary<GameChannelKey, object?>(channels) };
        }

        private bool ReadFlag(string error) => Byte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException(error)
        };

        private uint ReadIndex(uint count)
        {
            if (count == 0)
                return uint.MaxValue;
            var index = UInt();
            if (index >= count)
                throw new InvalidDataException("Invalid SDK field index.");
            return index;
        }

        private object Value(GameValueType type) => type switch
        {
            GameValueType.Bool => ReadFlag("Invalid game SDK boolean value."),
            GameValueType.U32 => UInt(),
            GameValueType.S32 => unchecked((int)UInt()),
            GameValueType.U64 => ULong(),
            GameValueType.S64 => unchecked((long)ULong()),
            GameValueType.Float => Single(),
            GameValueType.FVector => new GameVector(Single(), Single(), Single()),
            GameValueType.FPlacement => new GameFloatPlacement(Single(), Single(), Single(), Single(), Single(), Single()),
            GameValueType.DPlacement => new GamePlacement(Double(), Double(), Double(), Single(), Single(), Single()),
            GameValueType.Text => Text(),
            _ => throw new InvalidDataException("Unknown SDK field value type.")
        };

        internal GameEvent ReadEvent(byte type)
        {
            var time = ULong();
            var fields = GameProtocolFields.Event(type);
            var attributes = new object[fields.Count];
            for (var i = 0; i < attributes.Length; i++)
                attributes[i] = Value(fields[i]);
            var telemetry = ReadTelemetry(default, full: true);
            return type switch
            {
                0x20 => new GameFine(time, (long)attributes[0], (string)attributes[1], telemetry),
                0x21 => new GameToll(time, (long)attributes[0], telemetry),
                0x22 => new GameFerry(time, (long)attributes[0], (string)attributes[1], (string)attributes[2],
                    (string)attributes[3], (string)attributes[4], telemetry),
                0x23 => new GameTrain(time, (long)attributes[0], (string)attributes[1], (string)attributes[2],
                    (string)attributes[3], (string)attributes[4], telemetry),
                0x24 => new GameJobCancelled(time, (long)attributes[0], telemetry),
                0x25 => new GameJobDelivered(time, (long)attributes[0], (int)attributes[1], (float)attributes[2],
                    (float)attributes[3], (uint)attributes[4], (bool)attributes[5], (bool)attributes[6], telemetry),
                _ => throw new InvalidDataException($"Unsupported game event type: {type}.")
            };
        }

        internal IReadOnlyDictionary<byte, GameConfiguration?> ReadVehicles()
        {
            var count = Byte();
            if (count == 0 || count > GameProtocolFields.Shifter + 1)
                throw new InvalidDataException("Invalid game vehicle configuration count.");
            Dictionary<byte, GameConfiguration?> values = new(count);
            for (var i = 0; i < count; i++)
            {
                var id = Byte();
                var scope = id switch
                {
                    0 => GameConfigScope.Truck,
                    _ when id <= GameProtocolFields.Trailers => GameConfigScope.Trailer,
                    _ when id == GameProtocolFields.Controls => GameConfigScope.Controls,
                    _ when id == GameProtocolFields.Shifter => GameConfigScope.Shifter,
                    _ => throw new InvalidDataException("Invalid game vehicle configuration identifier.")
                };
                if (!values.TryAdd(id, ReadConfiguration(scope)))
                    throw new InvalidDataException("Duplicate game vehicle configuration.");
            }
            return new ReadOnlyDictionary<byte, GameConfiguration?>(values);
        }

        internal GameConfiguration? ReadConfiguration(GameConfigScope scope)
        {
            var count = UShort();
            if (count == ushort.MaxValue)
                return null;
            Require(count * 2);
            Dictionary<GameAttributeKey, object> values = new(count);
            uint? wheelCount = null;
            uint? lastWheelIndex = null;
            for (var i = 0; i < count; i++)
            {
                var field = GameProtocolFields.Attribute(Byte());
                if ((field.Scope & scope) == 0)
                    throw new InvalidDataException("Game configuration attribute has the wrong scope.");
                var key = new GameAttributeKey(field.Id, ReadIndex(field.IndexCount));
                var value = Value(field.Type);
                if (!values.TryAdd(key, value))
                    throw new InvalidDataException("Duplicate game configuration attribute.");
                if (field.UsesWheelCount)
                    lastWheelIndex = Math.Max(lastWheelIndex ?? 0, key.Index);
                else if (field.Name == "wheels.count")
                    wheelCount = (uint)value;
            }
            if (lastWheelIndex is uint index && (wheelCount is null || index >= wheelCount.Value))
                throw new InvalidDataException("Game wheel configuration index is outside its reported wheel count.");
            return new(new ReadOnlyDictionary<GameAttributeKey, object>(values));
        }

        internal GameInformation ReadGameInfo() => new(Text(), Text(), Text(), Text(), Text(), Text(), UInt(), UInt());

        private string Text()
        {
            var length = UShort();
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
