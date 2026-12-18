using System.Globalization;
using System.Text.RegularExpressions;

namespace LinkEts2Nav.Input;

internal enum GameValueType { Bool, U32, S32, U64, S64, Float, FVector, FPlacement, DPlacement, Text }

[Flags]
internal enum GameConfigScope { Truck = 1, Trailer = 2, Vehicle = Truck | Trailer, Controls = 4, Shifter = 8, Job = 16 }

internal sealed record GameChannelField(ushort Id, string Name, bool Trailer, uint IndexCount, GameValueType Type);
internal sealed record GameAttributeField(byte Id, string Name, GameConfigScope Scope, uint IndexCount,
    GameValueType Type, bool UsesWheelCount);

internal static partial class GameProtocolFields
{
    private static readonly Dictionary<ushort, GameChannelField> Channels = [];
    private static readonly Dictionary<byte, GameAttributeField> Attributes = [];
    private static readonly Dictionary<byte, List<GameValueType>> Events = [];

    static GameProtocolFields()
    {
        const string resource = "LinkEts2Nav.GameProtocol.Fields";
        using var stream = typeof(GameProtocolFields).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException("The game protocol field table is missing.");
        using var input = new StreamReader(stream);
        var limits = new Dictionary<string, uint>(StringComparer.Ordinal) { ["SdkIndex"] = uint.MaxValue };
        while (input.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            var row = FieldRow().Match(line);
            if (!row.Success)
                throw new InvalidOperationException("Invalid game protocol field table row.");
            var values = row.Groups[2].Value.Split(", ", StringSplitOptions.TrimEntries);
            switch (row.Groups[1].Value)
            {
                case "LIMIT":
                    limits.Add(values[0], uint.Parse(values[1], CultureInfo.InvariantCulture));
                    break;
                case "CHANNEL":
                    var channel = new GameChannelField(Id(values[0]), Name(values[2]), values[1] == "Trailer",
                        IndexCount(values[4], limits), Enum.Parse<GameValueType>(values[3]));
                    Channels.Add(channel.Id, channel);
                    break;
                case "ATTRIBUTE":
                    bool usesWheelCount = values[4] == "ConfiguredWheels";
                    var attribute = new GameAttributeField((byte)Id(values[0]), Name(values[2]),
                        Enum.Parse<GameConfigScope>(values[1]), usesWheelCount ? uint.MaxValue : IndexCount(values[4], limits),
                        Enum.Parse<GameValueType>(values[3]), usesWheelCount);
                    Attributes.Add(attribute.Id, attribute);
                    break;
                case "EVENT_FIELD":
                    var eventId = (byte)Id(values[0]);
                    if (!Events.TryGetValue(eventId, out var fields))
                        Events.Add(eventId, fields = []);
                    fields.Add(Enum.Parse<GameValueType>(values[3]));
                    break;
                default:
                    throw new InvalidOperationException("Unknown game protocol field table entry.");
            }
        }
        Trailers = checked((byte)limits["Trailers"]);
        MaxTelemetryEntries = 4 + Channels.Values.Sum(field =>
            (field.Trailer ? Trailers : 1) * (int)Math.Max(1, field.IndexCount));
    }

    internal static byte Trailers { get; }
    internal const byte Truck = 0;
    internal const byte FirstTrailer = 1;
    internal static byte Controls => (byte)(FirstTrailer + Trailers);
    internal static byte Shifter => (byte)(Controls + 1);
    internal static int MaxTelemetryEntries { get; }

    internal static GameChannelField Channel(ushort id) => Channels.TryGetValue(id, out var field)
        ? field : throw new InvalidDataException("Invalid game telemetry field identifier.");

    internal static GameAttributeField Attribute(byte id) => Attributes.TryGetValue(id, out var field)
        ? field : throw new InvalidDataException("Invalid game configuration attribute identifier.");

    internal static IReadOnlyList<GameValueType> Event(byte id) => Events.TryGetValue(id, out var fields)
        ? fields : throw new InvalidDataException($"Unsupported game event type: {id}.");

    private static ushort Id(string value) => ushort.Parse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static string Name(string value) => value[1..^1];
    private static uint IndexCount(string value, Dictionary<string, uint> limits) =>
        value == "0" ? 0 : limits[value];

    [GeneratedRegex(@"^([A-Z_]+)\((.*)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldRow();
}
