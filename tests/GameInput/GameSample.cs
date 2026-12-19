using LinkEts2Nav.Input;
using System.Text;

namespace LinkEts2Nav.Tests;

internal static class GameSample
{
    internal const ulong Time = 100;
    internal const ulong PausedTime = 90;
    internal const ulong RenderTime = 110;
    internal const float Speed = 10;

    internal static byte[] Full(bool pressure = false, string userDirectory = "saves") => Message(0x10, writer =>
    {
        writer.Write((byte)63);
        if (pressure)
            PressureTelemetry(writer);
        else
            Telemetry(writer, Speed, Time, PausedTime, RenderTime, paused: true, cargo: true);

        writer.Write((byte)(pressure ? 13 : 5));
        Vehicle(writer, 0, "Truck", 14);
        if (pressure)
            for (byte id = 1; id <= 10; id++)
                Vehicle(writer, id, $"Trailer {id}", 14);
        else
        {
            Vehicle(writer, 1, "First", 14);
            Vehicle(writer, 10, "Last", 14);
        }
        writer.Write((byte)11);
        writer.Write((ushort)0);
        writer.Write((byte)12);
        writer.Write((ushort)1);
        writer.Write((byte)0x25);
        writer.Write(2u);

        var routeCount = pressure ? 6001 : 4;
        writer.Write((ushort)routeCount);
        for (var i = 0; i < routeCount; i++)
        {
            writer.Write((ulong)(i / 2 + 1));
            writer.Write((float)(routeCount - i) * 100);
            writer.Write((float)(routeCount - i) * 12);
        }

        var lightCount = pressure ? 41 : 4;
        writer.Write((ushort)lightCount);
        for (var i = 0; i < lightCount; i++)
        {
            writer.Write(i != 3);
            if (i != 3)
            {
                writer.Write(i == 1 ? 102ul : 101ul);
                writer.Write(1u);
            }
            for (var coordinate = 0; coordinate < 7; coordinate++)
                writer.Write((float)(i + coordinate));
            writer.Write((uint)i);
            writer.Write(i + .25f);
        }

        foreach (var value in new[] { "eut2", "1.62.4.3", "game/bin/eurotrucks2.exe", "game", userDirectory, "1.62.0" })
            Text(writer, value);
        writer.Write(0x10001u);
        writer.Write(0x10012u);
        if (pressure)
        {
            writer.Write((ushort)1);
            writer.Write((byte)0x2A);
            Text(writer, "cargo");
        }
        else
        {
            writer.Write(ushort.MaxValue);
        }
    });

    internal static byte[] ChangeSpeed(float speed) => Update(1, writer =>
    {
        writer.Write((ushort)1);
        writer.Write((ushort)4);
        writer.Write(speed);
    });

    internal static byte[] NextFrame() => Update(1, writer => Telemetry(writer, 11, 101, 91, 111));

    internal static byte[] Cargo(bool available) => Update(1, writer =>
    {
        writer.Write((ushort)1);
        writer.Write((ushort)(available ? 0x6E : 0x806E));
        if (available)
            writer.Write(0f);
    });

    internal static byte[] EmptyJob() => Update(32, writer => writer.Write((ushort)0));

    internal static byte[] ChangeVehicles(string name, int? wheels) => Update(2, writer =>
    {
        writer.Write((byte)3);
        Vehicle(writer, 0, name, 14);
        Vehicle(writer, 1, "First", wheels);
        Vehicle(writer, 10, "Last", 14);
    });

    internal static byte[] ChangeLists() => Update(12, writer =>
    {
        writer.Write((ushort)1); // Route prefix.
        writer.Write((ushort)1); // Number of light patches.
        writer.Write((ushort)2); // Light slot.
        writer.Write(8u);
        writer.Write(6.25f);
    }, partial: 12);

    internal static byte[] UnavailableLists() => Update(12, writer =>
    {
        writer.Write(ushort.MaxValue);
        writer.Write(ushort.MaxValue);
    });

    internal static byte[] EmptyLists() => Update(12, writer =>
    {
        writer.Write((ushort)0);
        writer.Write((ushort)0);
    });

    internal static byte[] Event(byte type, float speed = Speed, ulong time = 101) => Message(type, writer =>
    {
        writer.Write(time);
        // Test-V3EventsAndAvailability uses these native event attribute values.
        writer.Write(-5000000015L);
        switch (type)
        {
            case 0x20:
                Text(writer, "fine.offence-16");
                break;
            case 0x22:
            case 0x23:
                Text(writer, "source.id-16");
                Text(writer, "target.id-17");
                Text(writer, "source.name-18");
                Text(writer, "target.name-19");
                break;
            case 0x25:
                writer.Write(-16);
                writer.Write(17.25f);
                writer.Write(18.25f);
                writer.Write(19u);
                writer.Write(false);
                writer.Write(true);
                break;
        }
        Telemetry(writer, speed, Time, PausedTime, RenderTime, cargo: true);
    });

    private static byte[] Update(byte groups, Action<BinaryWriter> payload, byte partial = 0) =>
        Message(0x11, writer =>
        {
            writer.Write(groups);
            writer.Write(partial);
            payload(writer);
        });

    private static byte[] Message(byte type, Action<BinaryWriter> payload)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)3);
        writer.Write(type);
        payload(writer);
        return stream.ToArray();
    }

    internal static byte[] NewConnection() => Message(0x10, writer =>
    {
        writer.Write((byte)1);
        Telemetry(writer, 60, 200, 190, 210);
    });

    private static void Telemetry(BinaryWriter writer, float speed, ulong time, ulong pausedTime, ulong render,
        bool paused = false, bool cargo = false)
    {
        writer.Write((ushort)(cargo ? 9 : 6));
        Timestamps(writer, time, pausedTime, render, paused);
        writer.Write((ushort)4);
        writer.Write(speed);
        writer.Write((ushort)0x51);
        writer.Write(12.5f);
        if (cargo)
        {
            writer.Write((ushort)0x6E);
            writer.Write(0f);
            WriteChannel(writer, GameProtocolFields.Channel(0x69), 0, 13, 11);
            WriteChannel(writer, GameProtocolFields.Channel(0x69), 9, 13, 77);
        }
    }

    private static void Timestamps(BinaryWriter writer, ulong time, ulong pausedTime, ulong render, bool paused)
    {
        writer.Write((ushort)1);
        writer.Write(time);
        writer.Write((ushort)2);
        writer.Write(paused);
        writer.Write((ushort)5);
        writer.Write(pausedTime);
        writer.Write((ushort)6);
        writer.Write(render);
    }

    internal static IEnumerable<GameChannelField> Channels()
    {
        // v3 CHANNEL IDs are contiguous except for the four fixed telemetry fields.
        yield return GameProtocolFields.Channel(3);
        yield return GameProtocolFields.Channel(4);
        for (ushort id = 7; id <= 0x6E; id++)
            yield return GameProtocolFields.Channel(id);
    }

    private static void PressureTelemetry(BinaryWriter writer)
    {
        writer.Write((ushort)GameProtocolFields.MaxTelemetryEntries);
        Timestamps(writer, 50, 40, 60, paused: false);
        foreach (var field in Channels())
        {
            var trailers = field.Trailer ? 10 : 1;
            for (byte trailer = 0; trailer < trailers; trailer++)
                for (uint index = 0; index < Math.Max(1u, field.IndexCount); index++)
                    WriteChannel(writer, field, trailer, index, Seed(field.Id, trailer, index));
        }
    }

    internal static int Seed(ushort id, byte trailer, uint index) => id * 100 + trailer * 40 + (int)index;

    private static void WriteChannel(BinaryWriter writer, GameChannelField field, byte trailer, uint index, int seed)
    {
        writer.Write(field.Id);
        if (field.Trailer)
            writer.Write(trailer);
        if (field.IndexCount != 0)
            writer.Write(index);
        switch (Value(field.Type, seed))
        {
            case bool value: writer.Write(value); break;
            case uint value: writer.Write(value); break;
            case int value: writer.Write(value); break;
            case ulong value: writer.Write(value); break;
            case long value: writer.Write(value); break;
            case float value: writer.Write(value); break;
            case GameVector value:
                writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z);
                break;
            case GameFloatPlacement value:
                writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z);
                writer.Write(value.Heading); writer.Write(value.Pitch); writer.Write(value.Roll);
                break;
            case GamePlacement value:
                writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z);
                writer.Write(value.Heading); writer.Write(value.Pitch); writer.Write(value.Roll);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    internal static object Value(GameValueType type, int seed) => type switch
    {
        GameValueType.Bool => seed % 2 != 0,
        GameValueType.U32 => (uint)seed,
        GameValueType.S32 => -seed,
        GameValueType.U64 => 5_000_000_000UL + (ulong)seed,
        GameValueType.S64 => -5_000_000_000L - seed,
        GameValueType.Float => seed + .25f,
        GameValueType.FVector => new GameVector(seed + .25f, seed + .5f, seed + .75f),
        GameValueType.FPlacement => new GameFloatPlacement(seed, seed + 1, seed + 2, seed + 3, seed + 4, seed + 5),
        GameValueType.DPlacement => new GamePlacement(seed, seed + 1, seed + 2, seed + 3, seed + 4, seed + 5),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static void Vehicle(BinaryWriter writer, byte id, string name, int? wheels)
    {
        writer.Write(id);
        if (wheels is not int count)
        {
            writer.Write(ushort.MaxValue);
            return;
        }
        writer.Write((ushort)(2 + count));
        writer.Write((byte)0x0A);
        Text(writer, name);
        writer.Write((byte)0x1E);
        writer.Write((uint)count);
        for (uint wheel = 0; wheel < count; wheel++)
        {
            writer.Write((byte)0x22);
            writer.Write(wheel);
            writer.Write(id * 100 + wheel + .25f);
        }
    }

    private static void Text(BinaryWriter writer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }
}
