using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NavigationPlanningPipelineTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public async Task AnUnresolvedPreviousExitKeepsAnAlreadyQueuedBriefingWithoutTriggeringItAgain()
    {
        await using var playback = new GuidancePlaybackManager(null, new NeverPlay(), () => null,
            cancellationToken: TestContext.Current.CancellationToken);
        var guidance = new GuidanceCoordinator(playback: playback);
        var planner = new NavigationEventPlanner();
        var target = Action("target", 500, 540);
        var previous = Action("previous", 140, null);
        var vehicle = new VehicleSnapshot(0, 0, 0, 0, 10, 1, true, false, 1, Now);
        var frame = new GameDataSnapshot(vehicle, RouteSnapshot.Parse([], Now), RouteAvailability.None, "session", true);
        GuidanceSourcePlan Plan(params NavigationManeuver[] actions) =>
            planner.Build(frame.SessionId, frame.Route.Revision, Now, 0, actions, true, false, false,
                guidance.Scheduler, coordinateFrame: "frame");

        guidance.Publish(Plan(target));
        guidance.Tick(frame, Now);
        Assert.Single(playback.Pending);

        var blocked = Plan(previous, target);
        var targetEvidence = Assert.Single(blocked.ActionPlanning, action => action.EventId.StartsWith("target@", StringComparison.Ordinal));
        Assert.Equal(NavigationBriefingReason.WaitingForPreviousExit, targetEvidence.Reason);
        Assert.Null(targetEvidence.FirstAlong);
        guidance.Publish(blocked);
        guidance.Tick(frame, Now);
        Assert.Equal(targetEvidence.EventId,Assert.Single(playback.Pending).EventId);

        var refined = Plan(previous with { EndDistanceMeters = 240 }, target);
        var ready = Assert.Single(refined.ActionPlanning, action => action.EventId == targetEvidence.EventId);
        Assert.Equal(NavigationBriefingReason.PreviousExit, ready.Reason);
        Assert.Equal(240, ready.FirstAlong);
        Assert.True(ready.RequiresCrossing);
        guidance.Publish(refined);
        guidance.UpdateProgress("navigation", frame.SessionId, 240, Now, true);
        guidance.Tick(frame, Now);
        Assert.DoesNotContain(guidance.LatestTriggers,r=>r.Disposition==TriggerDisposition.Queued&&r.Event.Id==targetEvidence.EventId);
        guidance.UpdateProgress("navigation", frame.SessionId, 241, Now, true);
        guidance.Tick(frame, Now);
        Assert.Contains(playback.Pending, item => item.EventId == targetEvidence.EventId);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProvenTollExitConstrainsTheFollowingActionAndReleasesItOnPassageOrDetour(bool detour)
    {
        await using var playback = new GuidancePlaybackManager(null, new NeverPlay(), () => null,
            cancellationToken: TestContext.Current.CancellationToken);
        var guidance = new GuidanceCoordinator(playback: playback);
        var planner = new NavigationEventPlanner();
        var toll = new NavigationManeuver("gate", ManeuverKind.ApproachTollGate, 300, "gate-in", "gate-out")
            { EndDistanceMeters = 300 };
        var target = Action("target", 500, 540);
        var vehicle = new VehicleSnapshot(0, 0, 0, 0, 10, 1, true, false, 1, Now);
        var frame = new GameDataSnapshot(vehicle, RouteSnapshot.Parse([], Now), RouteAvailability.None, "session", true);
        GuidanceSourcePlan Plan(double along, params NavigationManeuver[] barriers) =>
            planner.Build(frame.SessionId, frame.Route.Revision, Now, along,
                [target with { DistanceMeters = 500 - along, EndDistanceMeters = 540 - along }],
                true, false, false, guidance.Scheduler, coordinateFrame: "frame", passageConstraints: barriers);

        guidance.Publish(Plan(0));
        guidance.Tick(frame, Now);
        Assert.Single(playback.Pending);

        var withGate = Plan(0, toll);
        var targetEvidence = Assert.Single(withGate.ActionPlanning, action => action.Kind == ManeuverKind.TurnRight);
        Assert.Equal(300, targetEvidence.FirstAlong);
        Assert.True(targetEvidence.RequiresCrossing);
        Assert.DoesNotContain(withGate.Triggers, trigger => trigger.EventId.StartsWith("gate@", StringComparison.Ordinal));
        guidance.Publish(withGate);
        guidance.UpdateProgress("navigation", frame.SessionId, 300, Now, true);
        guidance.Tick(frame, Now);
        Assert.Equal(targetEvidence.EventId,Assert.Single(playback.Pending).EventId);

        double along = detour ? 250 : 301;
        guidance.Publish(Plan(along));
        guidance.Tick(frame, Now);
        Assert.Equal(targetEvidence.EventId, Assert.Single(playback.Pending).EventId);
    }
}
