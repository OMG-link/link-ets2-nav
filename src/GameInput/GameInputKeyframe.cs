namespace LinkEts2Nav.Input;

internal readonly record struct GameConnection(bool EverConnected, bool Connected);

internal sealed record GameInputKeyframe(GameConnection Connection, GameState? State, GameLogParser Parser, bool HasArchiveChecks)
{
    private const byte LegacyVersion = 1;
    private const byte Version = 2;

    internal static byte[] Encode(GameConnection connection, GameInputFrame? frame, GameLogParser parser) =>
        GameReplayData.Encode(writer =>
        {
            writer.Write(Version);
            writer.Write(connection.EverConnected);
            writer.Write(connection.Connected);
            GameReplayData.WriteBytes(writer, frame is null ? [] : GameStateEncoder.Encode(frame));
            GameReplayData.WriteBytes(writer, parser.EncodeConfiguration());
            GameReplayData.WriteBytes(writer, parser.EncodeProgress());
        });

    internal static GameInputKeyframe Decode(ReadOnlyMemory<byte> data)
    {
        var reader = new GameReplayReader(data);
        var version = reader.Byte();
        if (version is not (LegacyVersion or Version))
            throw new InvalidDataException("Unsupported GameInput keyframe version.");

        var connection = new GameConnection(reader.Boolean(), reader.Boolean());
        var raw = reader.Bytes();
        var hasArchiveChecks = version == Version;
        var parser = GameLogParser.Restore(reader.Bytes(), reader.Bytes(), hasArchiveChecks);
        reader.ExpectEnd();
        if ((!connection.EverConnected && connection.Connected) || (!connection.Connected && !raw.IsEmpty))
            throw new InvalidDataException("Invalid GameInput keyframe connection state.");

        GameState? state = null;
        if (!raw.IsEmpty)
        {
            var full = GamePipeMessage.Parse(raw);
            var snapshot = new GameStateDecoder().DecodeAndValidate(full) as GameStateSnapshot;
            state = (snapshot ?? throw new InvalidDataException("Expected a full game state in the keyframe.")).Value;
        }
        return new(connection, state, parser, hasArchiveChecks);
    }

    internal static bool EqualState(GameInputFrame? frame, GameState? state)
    {
        if (frame is null || state is null)
            return frame is null && state is null;

        return frame.Telemetry with { Channels = null } == state.Telemetry with { Channels = null } &&
            EqualDictionary(frame.Telemetry.Channels, state.Telemetry.Channels, Equals) &&
            EqualDictionary(frame.Vehicles, state.Vehicles, EqualConfiguration) &&
            frame.Route.Known == state.Route.Known && EqualList(frame.Route.Value, state.Route.Value) &&
            frame.Lights.Known == state.Lights.Known && EqualList(frame.Lights.Value, state.Lights.Value) &&
            frame.Game == state.Game &&
            frame.Job.Known == state.Job.Known && EqualConfiguration(frame.Job.Value, state.Job.Value);
    }

    private static bool EqualConfiguration(GameConfiguration? first, GameConfiguration? second) =>
        first is null || second is null ? first is null && second is null :
            EqualDictionary(first.Attributes, second.Attributes, Equals);

    private static bool EqualDictionary<TKey, TValue>(IReadOnlyDictionary<TKey, TValue>? first,
        IReadOnlyDictionary<TKey, TValue>? second, Func<TValue, TValue, bool> equal) where TKey : notnull
    {
        if (first is null || second is null)
            return first is null && second is null;
        return first.Count == second.Count &&
            first.All(pair => second.TryGetValue(pair.Key, out var value) && equal(pair.Value, value));
    }

    private static bool EqualList<T>(IReadOnlyList<T>? first, IReadOnlyList<T>? second) =>
        first is null || second is null ? first is null && second is null : first.SequenceEqual(second);
}
