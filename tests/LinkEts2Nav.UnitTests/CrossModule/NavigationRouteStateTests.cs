using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NavigationRouteStateTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "RuntimeSpeechPlayback")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConsumersThatSkippedTheReplacementStillReactOnce(bool returnsToOriginal)
    {
        var store = new GameSnapshotStore();
        store.UpdateVehicle(new(0,0,0,0,12,900,true,false,1,Now));
        store.UpdateRoute(Route(1, 2, 3));
        var initial = store.Capture(Now);
        var guidance = new GuidanceCoordinator();
        var journey = new NavigationJourneyTracker();
        Assert.Equal(NavigationJourneyNoticeKind.Start, journey.Update(initial, Now).Notice!.Kind);
        guidance.Observe(initial, Now);
        guidance.Publish(new("navigation", initial.SessionId, initial.Route.Revision, 0, true, Now, []));

        store.UpdateRoute(Route(1, 9, 3));
        store.UpdateRoute(returnsToOriginal ? Route(1, 2, 3) : Route(9, 3));
        var later = store.Capture(Now);
        guidance.Observe(later, Now);
        Assert.Equal(1,guidance.RoutePlanVersion);
        Assert.Empty(guidance.Timeline.Sources);
        Assert.Equal(NavigationJourneyNoticeKind.Replanned, journey.Update(later, Now).Notice!.Kind);
        guidance.Publish(new("navigation", later.SessionId, later.Route.Revision, 0, true, Now, []));
        guidance.Observe(later,Now);
        Assert.Equal(1,guidance.RoutePlanVersion);
        Assert.Single(guidance.Timeline.Sources);
        Assert.Null(journey.Update(later, Now).Notice);
    }
}
