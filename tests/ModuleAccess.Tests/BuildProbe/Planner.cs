using LinkEts2Nav.Playback;
using LinkEts2Nav.Replay;

internal static class Planner
{
    internal static void Plan(SpeechPlayback playback, ReplayRecorder replay)
    {
        var speech = SpeechTemplate.Create().CreateInstance();
        replay.AppendData("NavigationActions", default);
#if CHECK_DENIED_CALL
        replay.AppendData("Main", default);
        playback.Prepare(speech);
        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting("TestOnly");
#endif
    }
}
