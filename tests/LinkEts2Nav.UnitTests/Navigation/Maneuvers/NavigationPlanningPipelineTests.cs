using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NavigationPlanningPipelineTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);

    [Trait("Group", "Maneuvers")]
    [Theory]
    [InlineData(388, 500, 350, true)]
    [InlineData(300, 200, 300, false)]
    public void FirstBriefingCarriesAnIndependentStageAndSpokenDistance(int distance, int stage, int spoken, bool repeatsAt200)
    {
        var planner = new NavigationEventPlanner();
        var maneuver = new NavigationManeuver("turn", ManeuverKind.TurnRight, distance, "in", "out")
            { EntryDistanceMeters = distance - 4, EndDistanceMeters = distance + 25, UseJunctionOrdinal = true };
        var planned = planner.Build("session", "route", Now, 1000, [maneuver], true, false, false, new());
        var evidence = Assert.Single(planned.ActionPlanning);
        Assert.Equal(NavigationBriefingReason.ConfirmedPosition, evidence.Reason);
        Assert.Equal(1000, evidence.ConfirmedAt);
        Assert.Equal(1000 + distance - 4, evidence.EntryAlong);
        Assert.Equal(1000 + distance, evidence.ActionAlong);
        Assert.Equal(1000 + distance + 25, evidence.ExitAlong);
        Assert.Equal(stage, evidence.FirstStageMeters);
        Assert.Equal(spoken, evidence.SpokenPreviewMeters);
        Assert.Equal(stage, Assert.Single(planned.Triggers, trigger => trigger.Kind == SpeechTriggerKind.Overview).DistanceStageMeters);
        Assert.Equal(repeatsAt200, planned.Triggers.Any(trigger => trigger.Kind == SpeechTriggerKind.Advance && trigger.DistanceStageMeters == 200));
    }

    private static NavigationManeuver Action(string id, double at, double? end) =>
        new(id, ManeuverKind.TurnRight, at, "in", "out") { JunctionId = id, EndDistanceMeters = end };

    private sealed class NeverPlay : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file, CancellationToken token) => throw new InvalidOperationException("No audio was supplied.");
    }
}
