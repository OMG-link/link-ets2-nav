namespace LinkEts2Nav.Runtime;

internal sealed class NavigationHostSession(
    GuidanceCoordinator guidance,
    WarningPipeline warnings,
    NavigationRuntime navigation,
    TrafficLightReminderRuntime trafficLights,
    GameSnapshotStore snapshots)
{
    private enum Transition { VehicleSession, FerryArrival, MapUnload, MapSourceChange }

    private string? sessionId;

    internal bool Observe(GameDataSnapshot data, DateTimeOffset now, BackgroundMapScanner? scanner, bool processJourney = true)
    {
        bool changed = sessionId != data.SessionId;
        if (changed)
        {
            var arrival = data.FerryArrival;
            var transition = arrival is not null && arrival.PreviousSessionId == sessionId && arrival.CurrentSessionId == data.SessionId
                ? Transition.FerryArrival : Transition.VehicleSession;
            Apply(transition, scanner, data.SessionId, arrival);
            sessionId = data.SessionId;
        }
        var route = guidance.ObserveFrame(data, now);
        if (processJourney) guidance.UpdateJourney(data, now, route);
        return changed;
    }

    internal void UnloadMap(BackgroundMapScanner scanner) => Apply(Transition.MapUnload, scanner, sessionId);

    internal void ChangeMapSource(BackgroundMapScanner scanner) => Apply(Transition.MapSourceChange, scanner, sessionId);

    private void Apply(Transition transition, BackgroundMapScanner? scanner, string? nextSessionId, VerifiedFerryArrival? arrival = null)
    {
        // On map changes, discard ingress samples before they can seed a new route or ferry expectation.
        if (transition is Transition.MapUnload or Transition.MapSourceChange)
            snapshots.ResetMapState();

        // Invalidate pending windows and stop old playback before clearing their consumers.
        scanner?.Invalidate();
        if (transition != Transition.FerryArrival || arrival is null || !guidance.TryResumeAfterFerry(arrival))
            guidance.ResetForSession(nextSessionId);
        warnings.Reset();
        navigation.Reset();
        trafficLights.Reset();
    }
}
