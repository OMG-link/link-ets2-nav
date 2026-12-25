using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Infrastructure;
using LinkEts2Nav.Replay;

internal static class Planner
{
    internal static void Plan(IReplayAppender replay, IReplayExporter exporter,
        IModuleLoggerRegistry diagnostics, IModuleContext context)
    {
        const string ModuleName = "NavigationActions";
        replay.AppendData(ModuleName, default);
        diagnostics.Register(ModuleName);
#if CHECK_DENIED_CALL
        context.GetDiagnostics();
        diagnostics.Register("Driver");
        replay.AppendData("Driver", default);
        exporter.SaveReplay("forbidden", null);
        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting("TestOnly");
#endif
    }
}
