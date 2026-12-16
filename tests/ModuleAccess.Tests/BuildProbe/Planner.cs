using LinkEts2Nav.Playback;

internal static class Planner
{
    internal static void Plan(SpeechPlayback playback)
    {
        var speech = SpeechTemplate.Create().CreateInstance();
#if CHECK_DENIED_CALL
        playback.Prepare(speech);
#endif
    }
}
