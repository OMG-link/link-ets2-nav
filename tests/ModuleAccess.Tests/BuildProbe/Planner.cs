using LinkEts2Nav.Replay;

internal static class Planner
{
    internal static void Plan(IReplayAppender replay, IReplayExporter exporter)
    {
        replay.AppendData("NavigationActions", default);
#if CHECK_DENIED_CALL
        replay.AppendData("Main", default);
        exporter.SaveReplay("forbidden", null);
        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting("TestOnly");
#endif
    }
}
