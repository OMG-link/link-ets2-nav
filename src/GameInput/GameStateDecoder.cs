using System.Buffers.Binary;
using System.Collections;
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
internal readonly partial record struct GameTelemetry(ulong SimulationTime, bool Paused, ulong PausedSimulationTime,
    ulong RenderTime, IReadOnlyDictionary<GameChannelKey, object?>? Channels)
{
    internal Reported<T?> Channel<T>(GameChannelKey key) where T : struct =>
        Channels is not null && Channels.TryGetValue(key, out var value)
            ? new(true, (T?)value) : default;
}

internal readonly record struct GameRouteNode(ulong Uid, float RemainingMeters, float RemainingSeconds);
internal readonly record struct GameLightId(ulong PrefabUid, uint Id);
internal readonly record struct GameLight(GameLightId? Identity,
    float X, float Y, float Z, float Qx, float Qy, float Qz, float Qw, uint State, float TimeRemaining);
internal sealed record GameInformation(string Id, string Version, string Executable, string Installation,
    string UserDirectory, string PluginVersion, uint SdkVersion, uint GameTelemetryVersion);
internal sealed class GameState
{
    private readonly Dictionary<GameChannelKey, object?> channels;
    private GameRoute? route;
    private GameLight[]? lightSlots;

    internal GameState(GameStateChanges full)
    {
        var telemetry = full.Telemetry.GetValueOrDefault();
        channels = telemetry.Channels ?? [];
        Telemetry = telemetry.ApplyScalars(default) with
        {
            Channels = new ReadOnlyDictionary<GameChannelKey, object?>(channels)
        };
        ApplyGroups(full);
    }

    public GameTelemetry Telemetry { get; private set; }
    public IReadOnlyDictionary<byte, GameConfiguration?>? Vehicles { get; private set; }
    public Reported<IReadOnlyList<GameRouteNode>?> Route { get; private set; }
    public Reported<IReadOnlyList<GameLight>?> Lights { get; private set; }
    public GameInformation? Game { get; private set; }
    public Reported<GameConfiguration?> Job { get; private set; }

    internal void Apply(GameStateChanges changes)
    {
        if (changes.Telemetry is { } telemetry)
        {
            if (telemetry.Channels is { } updatedChannels)
                foreach (var (key, value) in updatedChannels)
                    channels[key] = value;
            Telemetry = telemetry.ApplyScalars(Telemetry);
        }
        ApplyGroups(changes);
    }

    private void ApplyGroups(GameStateChanges changes)
    {
        if (changes.Vehicles is not null)
            Vehicles = changes.Vehicles;
        if (changes.Route.Known)
        {
            route = changes.Route.Value;
            Route = new(true, route);
        }
        if (changes.RoutePrefix != 0)
            route!.RemovePrefix(changes.RoutePrefix);
        if (changes.Lights.Known)
        {
            lightSlots = changes.Lights.Value;
            Lights = new(true, lightSlots is null ? null : Array.AsReadOnly(lightSlots));
        }
        if (changes.LightPatches is { } patches)
        {
            var slots = lightSlots!;
            foreach (var (index, patch) in patches)
                slots[index] = slots[index] with { State = patch.State, TimeRemaining = patch.TimeRemaining };
        }
        if (changes.Game is not null)
            Game = changes.Game;
        if (changes.Job.Known)
            Job = changes.Job;
    }
}

internal sealed class GameRoute(GameRouteNode[] nodes) : IReadOnlyList<GameRouteNode>
{
    private int start;

    public int Count => nodes.Length - start;
    public GameRouteNode this[int index] => (uint)index < (uint)Count
        ? nodes[start + index] : throw new ArgumentOutOfRangeException(nameof(index));

    internal void RemovePrefix(int count) => start += count;

    public IEnumerator<GameRouteNode> GetEnumerator()
    {
        for (var i = start; i < nodes.Length; i++)
            yield return nodes[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal readonly record struct GameTelemetryChanges(ulong? SimulationTime, bool? Paused, ulong? PausedSimulationTime,
    ulong? RenderTime, Dictionary<GameChannelKey, object?>? Channels)
{
    internal GameTelemetry ApplyScalars(GameTelemetry previous) => previous with
    {
        SimulationTime = SimulationTime ?? previous.SimulationTime,
        Paused = Paused ?? previous.Paused,
        PausedSimulationTime = PausedSimulationTime ?? previous.PausedSimulationTime,
        RenderTime = RenderTime ?? previous.RenderTime
    };
}

internal readonly record struct GameLightPatch(uint State, float TimeRemaining);
internal abstract record DecodedGameMessage;
internal sealed record GameStateSnapshot(GameState Value) : DecodedGameMessage;
internal sealed record GameStateChanges(GameTelemetryChanges? Telemetry, IReadOnlyDictionary<byte, GameConfiguration?>? Vehicles,
    Reported<GameRoute?> Route, ushort RoutePrefix, Reported<GameLight[]?> Lights,
    Dictionary<ushort, GameLightPatch>? LightPatches, GameInformation? Game, Reported<GameConfiguration?> Job) : DecodedGameMessage;
internal abstract record GameEvent(ulong SimulationTime, GameTelemetry Telemetry) : DecodedGameMessage;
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

internal sealed partial class GameStateDecoder
{
    private const byte Telemetry = 1, Vehicles = 2, Route = 4, Lights = 8, Game = 16, Job = 32;
    private const byte Groups = Telemetry | Vehicles | Route | Lights | Game | Job;
    private const byte Lists = Route | Lights;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal GameState? State { get; private set; }

    internal void Reset() => State = null;

    internal void Restore(GameState? state) => State = state;

    internal DecodedGameMessage DecodeAndValidate(GamePipeMessage message)
    {
        BeforeDecoding(message.Type);
        var reader = new Reader(message.Payload.Span);
        if (State is null)
        {
            if (message.Type != 0x10)
                throw new InvalidDataException("The first game message must be a full state.");

            var groups = reader.Byte();
            if ((groups & Telemetry) == 0 || (groups & ~Groups) != 0)
                throw new InvalidDataException("Invalid full game state group mask.");
            var full = ReadChanges(ref reader, groups, 0, full: true);
            reader.ExpectEnd();
            return new GameStateSnapshot(new(full));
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
                var updated = ReadChanges(ref reader, groups, partial, full: false);
                reader.ExpectEnd();
                return updated;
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

    internal GameEvent? Commit(DecodedGameMessage message)
    {
        BeforeCommit();
        // The plugin frame thread commits each decoded message before processing the next pipe record.
        switch (message)
        {
            case GameStateSnapshot snapshot:
                State = snapshot.Value;
                return null;
            case GameStateChanges changes:
                State!.Apply(changes);
                return null;
            case GameEvent gameEvent:
                return gameEvent;
            default:
                throw new ArgumentException("Unknown decoded game message.", nameof(message));
        }
    }

    partial void BeforeDecoding(byte type);
    partial void BeforeCommit();

    private GameStateChanges ReadChanges(ref Reader reader, byte groups, byte partial, bool full)
    {
        GameTelemetryChanges? telemetry = (groups & Telemetry) != 0 ? reader.ReadTelemetry(full) : null;
        var vehicles = (groups & Vehicles) != 0 ? reader.ReadVehicles() : null;
        Reported<GameRoute?> route = default;
        ushort routePrefix = 0;
        if ((partial & Route) != 0)
            routePrefix = reader.ReadRoutePrefix(State!.Route.Value);
        else if ((groups & Route) != 0)
            route = new(true, reader.ReadRoute());

        Reported<GameLight[]?> lights = default;
        Dictionary<ushort, GameLightPatch>? lightPatches = null;
        if ((partial & Lights) != 0)
            lightPatches = reader.ReadLightPatches(State!.Lights.Value);
        else if ((groups & Lights) != 0)
            lights = new(true, reader.ReadLights());

        var game = (groups & Game) != 0 ? reader.ReadGameInfo() : null;
        Reported<GameConfiguration?> job = (groups & Job) != 0 ? new(true, reader.ReadConfiguration(GameConfigScope.Job)) : default;
        return new(telemetry, vehicles, route, routePrefix, lights, lightPatches, game, job);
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

        internal GameTelemetryChanges ReadTelemetry(bool full)
        {
            var count = UShort();
            if (count == 0 || count > GameProtocolFields.MaxTelemetryEntries)
                throw new InvalidDataException("Invalid game telemetry field count.");

            GameTelemetryChanges result = default;
            const int requiredMask = 0x33; // IDs 1, 2, 5, 6
            var required = 0;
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
                channels ??= [];
                if (channels.ContainsKey(key))
                    throw new InvalidDataException("Duplicate game telemetry field.");
                channels.Add(key, missing ? null : Value(field.Type));
            }
            if (full && required != requiredMask)
                throw new InvalidDataException("Full game telemetry is missing required fields.");
            return result with { Channels = channels };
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
            var snapshot = ReadTelemetry(full: true);
            var telemetry = snapshot.ApplyScalars(default) with
            {
                Channels = snapshot.Channels is { } values ? new ReadOnlyDictionary<GameChannelKey, object?>(values) : null
            };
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
                    GameProtocolFields.Truck => GameConfigScope.Truck,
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

        internal GameRoute? ReadRoute()
        {
            var count = UShort();
            if (count == ushort.MaxValue)
                return null;
            Require(count * 16);
            var route = new GameRouteNode[count];
            for (var i = 0; i < route.Length; i++)
                route[i] = new(ULong(), Single(), Single());
            return new(route);
        }

        internal ushort ReadRoutePrefix(IReadOnlyList<GameRouteNode>? previous)
        {
            var count = UShort();
            if (previous is null || count == 0 || count >= previous.Count)
                throw new InvalidDataException("Invalid game route prefix removal.");
            return count;
        }

        internal GameLight[]? ReadLights()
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
            return lights;
        }

        internal Dictionary<ushort, GameLightPatch> ReadLightPatches(IReadOnlyList<GameLight>? previous)
        {
            var count = UShort();
            if (previous is null || count == 0 || count > previous.Count)
                throw new InvalidDataException("Invalid game light patch count.");

            Require(count * 10);
            Dictionary<ushort, GameLightPatch> patches = new(count);
            for (var i = 0; i < count; i++)
            {
                var index = UShort();
                if (index >= previous.Count || patches.ContainsKey(index))
                    throw new InvalidDataException("Invalid or duplicate game light patch index.");
                patches.Add(index, new(UInt(), Single()));
            }
            return patches;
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
