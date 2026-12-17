using LinkEts2Nav.Input;

internal static class DecoderAtomicity
{
    internal static void Check()
    {
        var decoder = new GameStateDecoder();
        var full = "0904000100010000000000000002000105000000000000000000060000000000000000000200" + new string('0', 74 * 2);
        decoder.Apply(new(0x10, Convert.FromHexString(full)));
        var before = decoder.State!;
        const string telemetry = "0100040000002041"; // Speed 10
        const string validLight = "0000080000000000803F"; // Slot 0, state 8, one second
        const string badLight = "02000200000000000000"; // Slot 2 is out of range
        try
        {
            decoder.Apply(new(0x11, Convert.FromHexString("0908" + telemetry + "0200" + validLight + badLight)));
            throw new InvalidOperationException("The decoder accepted a patch with an invalid final index.");
        }
        catch (InvalidDataException)
        {
            if (!ReferenceEquals(before, decoder.State) || before.Telemetry.Speed.Known ||
                before.Lights.Value![0].State != 0)
                throw new InvalidOperationException("A rejected patch changed the previous state.");
        }

        decoder.Apply(new(0x11, Convert.FromHexString("0908" + telemetry + "0100" + validLight)));
        if (decoder.State?.Telemetry.Speed.Value != 10 || decoder.State.Lights.Value![0].State != 8)
            throw new InvalidOperationException("The decoder did not apply the valid patch.");
    }
}
