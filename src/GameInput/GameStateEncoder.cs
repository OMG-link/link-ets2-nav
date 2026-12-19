namespace LinkEts2Nav.Input;

// A checkpoint uses the same full message layout that the receiver decodes.
internal static class GameStateEncoder
{
    internal static byte[] Encode(GameInputFrame frame) => GameReplayData.Encode(writer =>
    {
        writer.Write((byte)3);
        writer.Write((byte)0x10);
        var groups = 1;
        if (frame.Vehicles is not null) groups |= 2;
        if (frame.Route.Known) groups |= 4;
        if (frame.Lights.Known) groups |= 8;
        if (frame.Game is not null) groups |= 16;
        if (frame.Job.Known) groups |= 32;
        writer.Write((byte)groups);

        WriteTelemetry(writer, frame.Telemetry);
        if (frame.Vehicles is { } vehicles)
        {
            writer.Write(checked((byte)vehicles.Count));
            foreach (var (id, config) in vehicles.OrderBy(pair => pair.Key))
            {
                writer.Write(id);
                WriteConfiguration(writer, config);
            }
        }

        if (frame.Route.Known)
            WriteList(writer, frame.Route.Value, node =>
            {
                writer.Write(node.Uid);
                writer.Write(node.RemainingMeters);
                writer.Write(node.RemainingSeconds);
            });

        if (frame.Lights.Known)
            WriteList(writer, frame.Lights.Value, light =>
            {
                writer.Write(light.Identity.HasValue);
                if (light.Identity is { } id)
                {
                    writer.Write(id.PrefabUid);
                    writer.Write(id.Id);
                }
                writer.Write(light.X);
                writer.Write(light.Y);
                writer.Write(light.Z);
                writer.Write(light.Qx);
                writer.Write(light.Qy);
                writer.Write(light.Qz);
                writer.Write(light.Qw);
                writer.Write(light.State);
                writer.Write(light.TimeRemaining);
            });

        if (frame.Game is { } game)
        {
            WriteText(writer, game.Id);
            WriteText(writer, game.Version);
            WriteText(writer, game.Executable);
            WriteText(writer, game.Installation);
            WriteText(writer, game.UserDirectory);
            WriteText(writer, game.PluginVersion);
            writer.Write(game.SdkVersion);
            writer.Write(game.GameTelemetryVersion);
        }
        if (frame.Job.Known)
            WriteConfiguration(writer, frame.Job.Value);
    });

    private static void WriteTelemetry(BinaryWriter writer, GameTelemetry telemetry)
    {
        var channels = telemetry.Channels!;
        writer.Write(checked((ushort)(4 + channels.Count)));
        writer.Write((ushort)1);
        writer.Write(telemetry.SimulationTime);
        writer.Write((ushort)2);
        writer.Write(telemetry.Paused);
        writer.Write((ushort)5);
        writer.Write(telemetry.PausedSimulationTime);
        writer.Write((ushort)6);
        writer.Write(telemetry.RenderTime);

        foreach (var (key, value) in channels.OrderBy(pair => pair.Key.Id)
            .ThenBy(pair => pair.Key.Trailer).ThenBy(pair => pair.Key.Index))
        {
            var field = GameProtocolFields.Channel(key.Id);
            writer.Write((ushort)(key.Id | (value is null ? 0x8000 : 0)));
            if (field.Trailer)
                writer.Write(key.Trailer);
            if (field.IndexCount != 0)
                writer.Write(key.Index);
            if (value is not null)
                WriteValue(writer, value);
        }
    }

    private static void WriteConfiguration(BinaryWriter writer, GameConfiguration? config)
    {
        writer.Write(config is null ? ushort.MaxValue : checked((ushort)config.Attributes.Count));
        if (config is null)
            return;

        foreach (var (key, value) in config.Attributes.OrderBy(pair => pair.Key.Id).ThenBy(pair => pair.Key.Index))
        {
            writer.Write(key.Id);
            if (GameProtocolFields.Attribute(key.Id).IndexCount != 0)
                writer.Write(key.Index);
            WriteValue(writer, value);
        }
    }

    private static void WriteList<T>(BinaryWriter writer, IReadOnlyList<T>? values, Action<T> write)
    {
        writer.Write(values is null ? ushort.MaxValue : checked((ushort)values.Count));
        if (values is not null)
            foreach (var value in values)
                write(value);
    }

    private static void WriteText(BinaryWriter writer, string text)
    {
        var bytes = GameReplayData.Utf8.GetBytes(text);
        writer.Write(checked((ushort)bytes.Length));
        writer.Write(bytes);
    }

    private static void WriteValue(BinaryWriter writer, object value)
    {
        switch (value)
        {
            case bool v: writer.Write(v); break;
            case uint v: writer.Write(v); break;
            case int v: writer.Write(v); break;
            case ulong v: writer.Write(v); break;
            case long v: writer.Write(v); break;
            case float v: writer.Write(v); break;
            case string v: WriteText(writer, v); break;
            case GameVector v:
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
                break;
            case GameFloatPlacement v:
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
                writer.Write(v.Heading);
                writer.Write(v.Pitch);
                writer.Write(v.Roll);
                break;
            case GamePlacement v:
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
                writer.Write(v.Heading);
                writer.Write(v.Pitch);
                writer.Write(v.Roll);
                break;
            default: throw new InvalidDataException($"Unsupported game value type {value.GetType()}.");
        }
    }
}
