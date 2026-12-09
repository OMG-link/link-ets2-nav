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
    public async Task HostResumesAVerifiedFerryJourneyAndReplansOnlyForANewGoal(bool changedGoal)
    {
        var store = Store();
        await using var playback = new GuidancePlaybackManager(null,new NoAudio(),()=>null);
        var guidance = new GuidanceCoordinator(playback:playback) { JourneyEstimateProvider = _ => new(1000, 60, null) };
        var warnings = new WarningPlans();
        var host = new NavigationHostSession(guidance, new(guidance: guidance, warnings: new(warnings, guidance)), new(guidance, new()), store);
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
        Assert.Equal(1, warnings.Clears);
        string start = NavigationJourneyPrompts.Format(NavigationJourneyNoticeKind.Start, 1000, 60);
        string replan = NavigationJourneyPrompts.Format(NavigationJourneyNoticeKind.Replanned, 1000, 60);
        Assert.Equal(changedGoal ? new[] { start, replan } : [start], spoken);
        Assert.Equal(changedGoal ? replan : start,Assert.Single(playback.Pending).Text);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "RuntimeSpeechPlayback")]
    [Fact]
    public async Task OrdinaryHostSessionChangeInvalidatesMapNavigationWarningsAndPendingSpeechOnce()
    {
        await using var scanner = new BackgroundMapScanner(cancellationToken: TestContext.Current.CancellationToken);
        await using var playback = new GuidancePlaybackManager(null, new NoAudio(), () => null, cancellationToken: TestContext.Current.CancellationToken);
        var guidance = new GuidanceCoordinator(playback: playback) { JourneyEstimateProvider = _ => new(1000, 60, null) };
        var warnings = new WarningPlans();
        var navigation = new NavigationRuntime(guidance: guidance, warnings: new(warnings, guidance));
        var host = new NavigationHostSession(guidance, navigation, new(guidance, new()), new());
        var map = new TruckLib.ScsMap.Map();
        var road = TruckLib.ScsMap.Road.Add(map, Vector3.Zero, new(0, 0, 300), default);
        var route = RouteSnapshot.Parse([new(road.Node.Uid, 300, 30), new(road.ForwardNode.Uid, 0, 0)], Now);
        var first = new GameDataSnapshot(Pose(0,0) with { Z = 20, HeadingTurns = .5 }, route, RouteAvailability.Available, "old", true);
        var nearby = new NearbyMapSnapshot(map, [], [], []);
        var spoken = new List<string>();
        guidance.Queued += item => spoken.Add(item.Text);
        Assert.True(host.Observe(first, Now, scanner));
        navigation.Process(first, nearby, Now);
        int built = navigation.StructureBuildCount;
        Assert.True(built > 0);
        long scope = scanner.Retries.ScopeVersion;
        Assert.NotEmpty(playback.Pending);

        Assert.False(host.Observe(first, Now, scanner));
        navigation.Process(first, nearby, Now);
        Assert.Equal(scope, scanner.Retries.ScopeVersion);
        Assert.Equal(built, navigation.StructureBuildCount);
        Assert.Equal(1, warnings.Clears);

        var other = first with { SessionId = "teleported" };
        Assert.True(host.Observe(other, Now, scanner, processJourney: false));
        Assert.Empty(playback.Pending);
        Assert.Empty(guidance.Timeline.Sources);
        Assert.Equal(scope + 1, scanner.Retries.ScopeVersion);
        Assert.Equal(2, warnings.Clears);
        Assert.False(host.Observe(other, Now, scanner));
        navigation.Process(other, nearby, Now);
        Assert.Equal(built + 1, navigation.StructureBuildCount);
        Assert.Equal(2, spoken.Count(text => text.StartsWith("准备出发")));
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

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "RuntimeSpeechPlayback")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapTransitionsDiscardOldRouteAndPlaybackWithinTheSameVehicleSession(bool unload)
    {
        await using var scanner = new BackgroundMapScanner(cancellationToken: TestContext.Current.CancellationToken);
        await using var playback = new GuidancePlaybackManager(null, new NoAudio(), () => null, cancellationToken: TestContext.Current.CancellationToken);
        var store = new GameSnapshotStore();
        var map = new TruckLib.ScsMap.Map();
        var road = TruckLib.ScsMap.Road.Add(map, Vector3.Zero, new(0, 0, 300), default);
        var route = RouteSnapshot.Parse([new(road.Node.Uid, 300, 30), new(road.ForwardNode.Uid, 0, 0)], Now);
        store.UpdateVehicle(Pose(0, 0) with { Z = 20, HeadingTurns = .5 });
        store.UpdateRoute(route);
        store.SetTransportStations(Stations());
        store.UpdateTrafficSignals(new(Now, [new(1, Vector3.Zero, Quaternion.Identity, SignalPhase.Red, 1)]));
        var guidance = new GuidanceCoordinator(playback: playback) { JourneyEstimateProvider = _ => new(1000, 60, null) };
        var warnings = new WarningPlans();
        var navigation = new NavigationRuntime(guidance: guidance, warnings: new(warnings, guidance));
        var host = new NavigationHostSession(guidance, navigation, new(guidance, new()), store);
        var spoken = new List<string>();
        guidance.Queued += item => spoken.Add(item.Text);
        var before = store.Capture(Now);
        Assert.True(host.Observe(before, Now, scanner));
        var nearby = new NearbyMapSnapshot(map, [], [], []);
        navigation.Process(before, nearby, Now);
        int built = navigation.StructureBuildCount;
        Assert.True(built > 0);
        Assert.NotEmpty(playback.Pending);
        long scope = scanner.Retries.ScopeVersion;

        host.UnloadMap(scanner);

        var cleared = store.Capture(Now);
        Assert.Equal(before.SessionId, cleared.SessionId);
        Assert.Equal(RouteAvailability.Unknown, cleared.RouteAvailability);
        Assert.Empty(cleared.NavigationRoute.FullRoute.Nodes);
        Assert.Empty(cleared.TrafficSignals.Signals);
        Assert.Empty(playback.Pending);
        Assert.Empty(guidance.Timeline.Sources);
        Assert.Equal(scope + 1, scanner.Retries.ScopeVersion);
        Assert.Equal(2, warnings.Clears);
        Assert.False(host.Observe(cleared, Now, unload ? null : scanner));
        Assert.Single(spoken);

        store.UpdateRoute(route);
        var fresh = store.Capture(Now);
        Assert.False(host.Observe(fresh, Now, scanner));
        navigation.Process(fresh, nearby, Now);
        Assert.Equal(built + 1, navigation.StructureBuildCount);
        Assert.Equal(2, spoken.Count(text => text.StartsWith("准备出发")));
    }
}
