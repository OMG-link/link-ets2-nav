namespace LinkEts2Nav.Runtime;

internal sealed class NavigationHostSession(
    GuidanceCoordinator guidance,
    NavigationRuntime navigation,
    TrafficLightReminderRuntime trafficLights,
    GameSnapshotStore snapshots)
{
    private enum Transition { VehicleSession, FerryArrival, MapUnload }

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
        long planVersion = guidance.RoutePlanVersion;
        var route = guidance.ObserveFrame(data, now);
        if (guidance.RoutePlanVersion != planVersion)
        {
            scanner?.Replan(route.GeometryGeneration);
            trafficLights.Reset();
            snapshots.ExpectFerry(null);
        }
        else scanner?.ObserveRoute(route.GeometryGeneration);
        if (processJourney) guidance.UpdateJourney(data, now, route);
        return changed;
    }

    internal void UnloadMap(BackgroundMapScanner scanner) => Apply(Transition.MapUnload, scanner, sessionId);

    private void Apply(Transition transition, BackgroundMapScanner? scanner, string? nextSessionId, VerifiedFerryArrival? arrival = null)
    {
        // On map changes, discard ingress samples before they can seed a new route or ferry expectation.
        if (transition == Transition.MapUnload)
            snapshots.ResetMapState();

        // Discard old scan work before relocating navigation to the next spatial context.
        scanner?.Invalidate();
        bool continued = transition == Transition.FerryArrival && arrival is not null && guidance.TryResumeAfterFerry(arrival);
        if (!continued) guidance.ResetForSession(nextSessionId);
        if (continued) navigation.ResumeAfterFerry(arrival!.CurrentSessionId);
        else navigation.Reset();
        if (!continued) trafficLights.Reset();
    }
}
