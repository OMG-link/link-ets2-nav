namespace LinkEts2Nav;

internal sealed partial class NavigationSession
{
    internal static Action<long>? GameFrameStarting;
    internal static Action? Restarting;
    internal static bool RunFramesWithoutDelay;

    partial void ConfigureFrameInterval(ref int intervalMs)
    {
        if (RunFramesWithoutDelay) intervalMs = 0;
    }

    partial void BeforeGameFrame(long frame) => GameFrameStarting?.Invoke(frame);
    partial void BeforeRestart() => Restarting?.Invoke();
}
