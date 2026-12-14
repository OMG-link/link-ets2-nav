using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed partial class FerryTravelTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "RuntimeSpeechPlayback")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostPreservesTheJourneyAcrossSessionChangesOnlyForAStableRoute(bool changedGoal)
    {
        var store = Store();
        await using var playback = new GuidancePlaybackManager(null,new NoAudio(),()=>null);
        var guidance = new GuidanceCoordinator(playback:playback) { JourneyEstimateProvider = _ => new(1000, 60, null) };
        var host = new NavigationHostSession(guidance, new(guidance: guidance), new(guidance, new()), store);
        var spoken = new List<string>();
        guidance.Queued += item => spoken.Add(item.Text);
        Assert.True(host.Observe(store.Capture(Now), Now, null));
        store.UpdateVehicle(Pose(0,.1,2), Raw(true,"a","b"));
        store.UpdateVehicle(Pose(0,.2,3), Raw(true,"a","b"));
        store.UpdateVehicle(Pose(10000,.3,4), Raw(true,"a","b"));
        var now = Now.AddSeconds(.3);
        store.UpdateRoute(RouteSnapshot.Parse([new(changedGoal ? 1001UL : 999UL, 0, 0)], now));
        var arrived = store.Capture(now);
        Assert.NotNull(arrived.FerryArrival);
        Assert.True(host.Observe(arrived, now, null, processJourney: false));
        Assert.Single(spoken);
        Assert.False(host.Observe(arrived, now, null));
        Assert.False(host.Observe(arrived, now, null));
        string start=NavigationJourneyPrompts.Format(NavigationJourneyNoticeKind.Start,1000,60);
        Assert.Equal(changedGoal?[start,start]:new[]{start},spoken);
        Assert.Equal(start,Assert.Single(playback.Pending).Text);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "RuntimeSpeechPlayback")]
    [Fact]
    public void EarlyHostFramesReportLostPositionOnceAndWaitForActiveTelemetryToStartTheJourney()
    {
        var guidance = new GuidanceCoordinator { JourneyEstimateProvider = _ => new(1000, 60, null) };
        var store = Store();
        var host = new NavigationHostSession(guidance, new(guidance: guidance), new(guidance, new()), store);
        var spoken = new List<string>();
        guidance.Queued += item => spoken.Add(item.Text);
        var first = store.Capture(Now);
        var weak = first with { IsVehicleUsable = false, PositionSignal = new(true, 1) };
        host.Observe(weak with { Vehicle = weak.Vehicle! with { Paused = true } }, Now, null);
        Assert.Empty(spoken);
        host.Observe(weak, Now, null, processJourney: false);
        host.Observe(weak, Now, null, processJourney: false);
        Assert.Equal([PositionSignalTracker.Text], spoken);
        host.Observe(first, Now, null);
        Assert.Equal(2, spoken.Count);
        Assert.StartsWith("准备出发", spoken[1]);
    }


}
