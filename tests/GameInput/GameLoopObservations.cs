namespace LinkEts2Nav;

internal static class GameLoopObservations
{
    internal static Action<long>? GameFrameStarting;
    internal static Action? Restarting;
    internal static bool RunFramesWithoutDelay;
}
