namespace LinkEts2Nav.Runtime;

internal sealed class NavigationHostSession(
    GuidanceCoordinator guidance,
    NavigationRuntime navigation,
    TrafficLightReminderRuntime trafficLights,
    GameSnapshotStore snapshots)
{
    private enum Transition { VehicleSession, ContinuedRoute, MapUnload }

    private string? sessionId;

    internal bool Observe(GameDataSnapshot data, DateTimeOffset now, BackgroundMapScanner? scanner, bool processJourney = true)
    {
        bool changed = sessionId != data.SessionId;
        if (changed)
        {
            var transition=sessionId is not null&&guidance.ContinuesRoute(data)
                ?Transition.ContinuedRoute:Transition.VehicleSession;
            Apply(transition,scanner,data.SessionId,data);
            sessionId = data.SessionId;
        }
        long planVersion = guidance.RoutePlanVersion;
        var route = guidance.ObserveFrame(data, now);
        if (guidance.RoutePlanVersion != planVersion)
        {
            scanner?.Replan(route.GeometryGeneration);
            trafficLights.Reset();
        }
        else scanner?.ObserveRoute(route.GeometryGeneration);
        if (processJourney) guidance.UpdateJourney(data, now, route);
        return changed;
    }

    internal void UnloadMap(BackgroundMapScanner scanner) => Apply(Transition.MapUnload, scanner, sessionId);

    private void Apply(Transition transition, BackgroundMapScanner? scanner, string? nextSessionId, GameDataSnapshot? continuingFrame = null)
    {
        // On map changes, discard ingress samples before they can seed a new route or transfer.
        if (transition == Transition.MapUnload)
            snapshots.ResetMapState();

        // Discard old scan work before relocating navigation to the next spatial context.
        scanner?.Invalidate();
        if(transition==Transition.ContinuedRoute&&continuingFrame is {} frame)
        {
            guidance.ResumeRouteSession(frame);
            navigation.ResumeRouteSession(frame.SessionId);
        }
        else
        {
            guidance.ResetForSession(nextSessionId);
            navigation.Reset();
            trafficLights.Reset();
        }
    }
}
