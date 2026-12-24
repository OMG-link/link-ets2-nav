using LinkEts2Nav.Input;

internal static class DecoderAtomicity
{
    private static readonly GameChannelKey Speed = new(4);
    private const string FullTelemetry = "0400010001000000000000000200010500020000000000000006000300000000000000";
    private const string Speed10 = "0100040000002041";
    private const string ValidLight = "0000080000000000803F"; // Slot 0, state 8, one second.
    private const string InvalidLight = "02000200000000000000";

    internal static void Check()
    {
        try
        {
            GamePipeMessage.Parse(new byte[] { 3, 0 });
            throw new InvalidOperationException("The application accepted the framing probe's private message type.");
        }
        catch (InvalidDataException error) when (error.Message == "Unsupported game pipe message type: 0.") { }
        CheckRejectedChanges();
        CheckTelemetryChanges();
        CheckEventIsolation();
    }

    private static void CheckRejectedChanges()
    {
        var decoder = new GameStateDecoder();
        var route = "0300" + "01000000000000000000803F00000040" + "02000000000000000000004000008040" +
            "0300000000000000000040400000C040";
        var lights = "0200" + new string('0', 74 * 2);
        var fullTelemetryWithSpeed = "0500" + FullTelemetry[4..] + "04000000A040"; // Speed 5.
        Apply(decoder, 0x10, "0D" + fullTelemetryWithSpeed + route + lights);

        var state = decoder.State!;
        var telemetry = state.Telemetry;
        var initialSpeed = new Reported<float?>(true, 5);
        Require(telemetry.Speed == initialSpeed, "The full state must report the initial speed.");
        var originalRoute = state.Route.Value!.ToArray();
        var originalLights = state.Lights.Value!.ToArray();
        var prefix = "0D0C" + Speed10 + "0100";
        var valid = prefix + "0100" + ValidLight;
        foreach (var (wire, error) in new[]
        {
            (prefix + "0200" + ValidLight + InvalidLight, "Invalid or duplicate game light patch index."),
            (valid + "AA", "Unexpected trailing bytes in a game message.")
        })
        {
            try
            {
                decoder.DecodeAndValidate(Message(0x11, wire));
                throw new InvalidOperationException("The decoder accepted an invalid update.");
            }
            catch (InvalidDataException exception) when (exception.Message == error)
            {
                Require(ReferenceEquals(decoder.State, state) && state.Telemetry == telemetry && state.Telemetry.Speed == initialSpeed &&
                    state.Route.Value!.SequenceEqual(originalRoute) && state.Lights.Value!.SequenceEqual(originalLights),
                    "A rejected update changed the dynamic copy.");
            }
        }

        var decoded = decoder.DecodeAndValidate(Message(0x11, valid));
        Require(state.Telemetry == telemetry && state.Telemetry.Speed == initialSpeed &&
            state.Route.Value!.SequenceEqual(originalRoute) && state.Lights.Value!.SequenceEqual(originalLights),
            "Decoding a valid update mutated the dynamic copy.");
        decoder.Commit(decoded);
        Require(ReferenceEquals(decoder.State, state) && state.Telemetry.Speed.Value == 10 &&
            state.Route.Value!.SequenceEqual(originalRoute.Skip(1)) &&
            state.Lights.Value!.SequenceEqual(new[] { originalLights[0] with { State = 8, TimeRemaining = 1 }, originalLights[1] }),
            "The valid update did not commit all three changes.");

        var replacementRoute = "0200" + "04000000000000000000803F00000040" + "05000000000000000000004000008040";
        var replacementLights = "0100" + new string('0', 37 * 2);
        Apply(decoder, 0x11, "0C00" + replacementRoute + replacementLights);
        Apply(decoder, 0x11, "0C0C" + "0100" + "0100" + ValidLight);
        var remainingRoute = state.Route.Value!.ToArray();
        var remainingLights = state.Lights.Value!.ToArray();
        Require(remainingRoute.Length == 1 && remainingLights is [{ State: 8 }],
            "The later message did not patch the replaced lists.");
        foreach (var rejected in new[] { "04040200", "08080100" + InvalidLight })
        {
            try
            {
                Apply(decoder, 0x11, rejected);
                throw new InvalidOperationException("A patch outside the new list was accepted.");
            }
            catch (InvalidDataException)
            {
                Require(state.Route.Value!.SequenceEqual(remainingRoute) && state.Lights.Value!.SequenceEqual(remainingLights),
                    "A rejected patch changed the previously committed lists.");
            }
        }
    }

    private static void CheckTelemetryChanges()
    {
        var decoder = new GameStateDecoder();
        var full = decoder.DecodeAndValidate(Message(0x10, "01" + FullTelemetry));
        Require(decoder.State is null, "Decoding the first full state published it before commit.");
        decoder.Commit(full);
        var state = decoder.State!;
        var channels = state.Telemetry.Channels;
        Require(channels is { Count: 0 } && !state.Telemetry.Channel<float>(Speed).Known, "Speed must start unreported.");

        foreach (var (wire, changesSpeed, speed, time) in new (string, bool, float?, ulong?)[]
        {
            (Speed10, true, 10, null),
            ("010001000900000000000000", false, 10, 9),
            ("01000480", true, null, null),
            ("0100040000000000", true, 0, null)
        })
        {
            var previous = state.Telemetry.Channel<float>(Speed);
            var previousTime = state.Telemetry.SimulationTime;
            var update = (GameStateChanges)decoder.DecodeAndValidate(Message(0x11, "0100" + wire));
            var delta = update.Telemetry!.Value;
            Require(delta.SimulationTime == time && delta.Paused is null && delta.PausedSimulationTime is null &&
                delta.RenderTime is null && (changesSpeed
                    ? delta.Channels is { Count: 1 } && delta.Channels.TryGetValue(Speed, out var value) && Equals(value, speed)
                    : delta.Channels is null),
                "The decoded update must contain only the reported telemetry changes.");
            Require(ReferenceEquals(decoder.State, state) && ReferenceEquals(state.Telemetry.Channels, channels) &&
                state.Telemetry.Channel<float>(Speed) == previous && state.Telemetry.SimulationTime == previousTime,
                "Telemetry changed before commit.");
            decoder.Commit(update);
            Require(ReferenceEquals(state.Telemetry.Channels, channels) && state.Telemetry.Channel<float>(Speed) == new Reported<float?>(true, speed) &&
                state.Telemetry.SimulationTime == (time ?? previousTime), "Commit lost the speed report or replaced its dictionary.");
        }
    }

    private static void CheckEventIsolation()
    {
        var decoder = new GameStateDecoder();
        Apply(decoder, 0x10, "01" + FullTelemetry);
        Apply(decoder, 0x11, "0100" + Speed10);
        var state = decoder.State!;
        var fine = (GameFine)Apply(decoder, 0x20, "0400000000000000" + "FEFFFFFFFFFFFFFF" + "010041" +
            "0500" + FullTelemetry[4..] + Speed10[4..])!;
        var eventChannels = fine.Telemetry.Channels;
        Require(!ReferenceEquals(eventChannels, state.Telemetry.Channels) && state.Telemetry.Speed.Value == 10,
            "The fine shared the mutable channel dictionary or changed speed.");
        Apply(decoder, 0x11, "0100" + "02000100070000000000000004000000A041");
        Apply(decoder, 0x11, "0100" + "0200050008000000000000000480");
        decoder.Reset();
        Require(decoder.State is null, "Disconnect did not discard the dynamic copy.");
        Apply(decoder, 0x10, "01" + FullTelemetry.Replace("01000100000000000000", "01000900000000000000", StringComparison.Ordinal));
        Require(decoder.State is { } reconnected && !ReferenceEquals(reconnected, state) &&
            reconnected.Telemetry.SimulationTime == 9 && !reconnected.Telemetry.Speed.Known &&
            fine.SimulationTime == 4 && fine.Telemetry.SimulationTime == 1 && fine.Telemetry.PausedSimulationTime == 2 &&
            fine.Telemetry.RenderTime == 3 && fine.Telemetry.Channel<float>(Speed) == new Reported<float?>(true, 10) &&
            ReferenceEquals(fine.Telemetry.Channels, eventChannels), "An update or reconnect changed the saved event or retained old state.");
    }

    private static GameEvent? Apply(GameStateDecoder decoder, byte type, string hex) =>
        decoder.Commit(decoder.DecodeAndValidate(Message(type, hex)));

    private static GamePipeMessage Message(byte type, string hex) =>
        GamePipeMessage.Parse(new byte[] { 3, type }.Concat(Convert.FromHexString(hex)).ToArray());

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
