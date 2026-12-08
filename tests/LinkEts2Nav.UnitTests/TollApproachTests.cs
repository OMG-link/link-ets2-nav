using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed class TollApproachTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private const string TollAsset = "/prefab2/tollgate/plaza.ppd";
    private static Vector3 P(float x, float z = 0) => new(x, 0, z);

    private static (RouteEdge Edge, TollGateMap Map) Plaza(bool bypassRejoins, bool bypassHasGate = false)
    {
        NativeLaneCurve Curve(int index, Vector3 start, Vector3 end, params int[] next)
            => new(index, start, end, end - start, end - start, next, []);
        var geometry = new NativeLaneGeometry(45,
        [
            Curve(0, P(0), P(20), 1, 2),
            Curve(1, P(20), P(60), 3),
            Curve(2, P(20), P(28, 8), 4),
            Curve(3, P(60), P(100)),
            Curve(4, P(28, 8), P(60, 8), 5),
            Curve(5, P(60, 8), bypassRejoins ? P(60) : P(100, 8), bypassRejoins ? [3] : []),
            Curve(6, P(100, -5), P(0, -5))
        ])
        {
            Inputs = [new(1, 0, 0, 0), new(2, 0, 0, 6)],
            Outputs = bypassRejoins ? [new(2, 0, 0, 3), new(1, 0, 0, 6)]
                : [new(2, 0, 0, 3), new(3, 0, 0, 5), new(1, 0, 0, 6)]
        };
        // The representative intentionally omits the longer chain that can share its exact ports.
        var lane = new PrefabLanePath(45, 1, 2, 0, 0, 0, 0, 1, 1, [0, 1, 3], [P(0), P(20), P(60), P(100)], 100)
            { NativeGeometry = geometry };
        var edge = new RouteEdge("prefab:000000000000002D:0:1", 1, 2, lane.Points) { LanePaths = [lane] };
        var gates = new List<(ulong, TollGate)> { (45, new(1, 1, P(48, -2), TollBarrierKind.Manual)) };
        if (bypassHasGate) gates.Add((45, new(4, 9, P(49, 10), TollBarrierKind.Automatic)));
        return (edge, new(gates));
    }

    [Fact]
    public void ABypassRejoiningTheSamePortsPreventsAPreviewUntilTheTruckIsOnTheGatedBranch()
    {
        var (edge, map) = Plaza(bypassRejoins: true);
        var passage = Assert.IsType<TollRoutePassage>(TollRoutePassage.Build(edge, map));
        Assert.Null(passage.FromEntryMeters);
        Assert.Null(passage.RemainingOnReference(15, P(15), Vector3.UnitX));
        Assert.Equal(13, passage.RemainingOnReference(35, P(35), Vector3.UnitX)!.Value, 2);
        Assert.Null(passage.RemainingOnReference(39, P(39, 8), Vector3.UnitX));
        Assert.Null(passage.RemainingOnReference(55, P(55), Vector3.UnitX));
        Assert.Null(passage.RemainingOnReference(35, P(35), -Vector3.UnitX));
    }

    [Fact]
    public void DifferentGatedLanesUseTheSameActionStationOnAConfirmedPassage()
    {
        var (edge, gates) = Plaza(bypassRejoins: true, bypassHasGate: true);
        var passage = Assert.IsType<TollRoutePassage>(TollRoutePassage.Build(edge, gates));
        Assert.Equal(9, passage.RemainingOnReference(39, P(39), Vector3.UnitX)!.Value, 2);
        Assert.Equal(9, passage.RemainingOnReference(39, P(39, 8), Vector3.UnitX)!.Value, 2);
        Assert.Equal(0, passage.RemainingOnReference(48, P(48, 8), Vector3.UnitX)!.Value, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACompleteTraversalOnlyQueuesWhenTheGatedBranchBecomesInevitable(bool useGate)
    {
        var (edge, map) = Plaza(bypassRejoins: true);
        var approach = new RouteEdge("approach", 9, 1, [P(-300), P(0)]);
        var component = new RouteComponent([approach, edge], [(0, 1), (1, 2)], 3);
        var reference = new RouteReferenceStructure(component);
        var sdk = RouteSnapshot.Parse([new(9, 400, 50), new(1, 100, 10), new(2, 0, 0)], Now);
        var coordinator = new GuidanceCoordinator();
        var tolls = new TollApproachGuidance();
        var queuedAt = new List<int>();
        int i = 0;
        coordinator.Queued += item =>
        {
            if (item.Source == TollApproachGuidance.Source) queuedAt.Add(i);
        };
        Vector3[] positions = [P(-250), P(15), P(39, useGate ? 0 : 8), P(55, useGate ? 0 : 8), P(75)];
        for (; i < positions.Length; i++)
        {
            var position = positions[i];
            var now = Now.AddSeconds(i);
            var pose = new VehicleSnapshot(position.X, 0, position.Z, -.25, 10, 100, true, false, (ulong)i, now);
            var data = new GameDataSnapshot(pose, sdk, RouteAvailability.Available, "test", true);
            coordinator.Observe(data, now, processJourney: false);
            tolls.Update(coordinator, data, coordinator.RouteFor(data), map,
                reference.Project(i == 0 ? 0 : 1, position)!, Vector3.UnitX);
            coordinator.Tick(data, now);
        }
        Assert.Equal(useGate ? [2] : Array.Empty<int>(), queuedAt);
    }

    [Fact]
    public void AnUnresolvedNativeBranchCannotProveARequiredGate()
    {
        var (edge, map) = Plaza(bypassRejoins: true, bypassHasGate: true);
        var lane = Assert.Single(edge.LanePaths);
        var geometry = lane.NativeGeometry!;
        var incomplete = geometry with
        {
            Curves = geometry.Curves.Select(curve => curve.Index == 4
                ? curve with { MapIssue = new MapQueryFailure(MapQueryFailureKind.UnresolvedReference, "unresolved lane") } : curve).ToArray()
        };
        Assert.Null(TollRoutePassage.Build(edge with { LanePaths = [lane with { NativeGeometry = incomplete }] }, map));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void EveryRoutePathHasAGateEvenWithAnAlternativeOutletOrSeveralGatedLanes(bool bypassRejoins, bool bypassHasGate)
    {
        var (edge, map) = Plaza(bypassRejoins, bypassHasGate);
        var passage = Assert.IsType<TollRoutePassage>(TollRoutePassage.Build(edge, map));
        Assert.Equal(48, passage.FromEntryMeters!.Value, 2);
        if (bypassHasGate) Assert.Equal(9, passage.RemainingOnReference(39, P(39, 8), Vector3.UnitX)!.Value, 2);
        var reverse = edge with { StartNodeUid = 2, EndNodeUid = 1 };
        Assert.Null(TollRoutePassage.Build(reverse, map));
        if (!bypassRejoins) Assert.Null(TollRoutePassage.Build(edge with { EndNodeUid = 3 }, map));
    }

    [Fact]
    public void ProfileResolutionUsesDirectedGroupsAndTheMapInstanceOverride()
    {
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new() { Position = P(0) }, new() { Position = P(100) }],
            NavCurves = [new() { SemaphoreId = 1 }, new() { SemaphoreId = 11 }, new() { SemaphoreId = -1 }],
            Semaphores =
            [
                new() { Type = SemaphoreType.UseProfile, SemaphoreId = 1, Profile = "manual", Position = P(50) },
                new() { Type = SemaphoreType.UseProfile, SemaphoreId = 11, Profile = "automatic", Position = P(55, 8) },
                new() { Type = SemaphoreType.ModelOnly, SemaphoreId = 1, Profile = "manual", Position = P(50, 6) }
            ]
        };
        var prefab = new Prefab { Uid = 45, Nodes = [new Node { Position = P(0) }, new Node { Position = P(100) }] };
        var profiles = new Dictionary<string, IReadOnlyList<string?>>
        {
            ["manual"] = ["barrier_manual"], ["automatic"] = ["barrier_automatic"], ["lights"] = ["traffic_light"]
        };
        Assert.Equal(new[] { TollBarrierKind.Manual, TollBarrierKind.Automatic },
            TollGateMap.Build(prefab, TollAsset, new(descriptor, "", 0), profiles).Select(gate => gate.Kind));
        Assert.Equal(2, TollGateMap.Build(prefab, "/prefab2/toll_norway_small_sc.ppd", new(descriptor, "", 0), profiles).Count);
        Assert.Empty(TollGateMap.Build(prefab, "/prefab2/warehouse/gate.ppd", new(descriptor, "", 0), profiles));
        prefab.CustomSemaphores = true;
        Assert.Equal(11, Assert.Single(TollGateMap.Build(prefab, TollAsset, new(descriptor, "", 0), profiles,
            position => position.Z < 5)).SemaphoreId);
        prefab.SemaphoreProfile = "lights";
        Assert.Empty(TollGateMap.Build(prefab, TollAsset, new(descriptor, "", 0), profiles));
    }

    [Fact]
    public async Task PlaybackUsesNavigationStagesAcrossRefreshAndWithdrawsOnARouteChangeOrGatePassage()
    {
        var (toll, map) = Plaza(bypassRejoins: true, bypassHasGate: true);
        var approach = new RouteEdge("approach", 9, 1, [P(-1400), P(0)]);
        RouteSnapshot Route(ulong end, int length, DateTimeOffset time)
            => RouteSnapshot.Parse([new(9, length + 100, 50), new(1, 100, 10), new(end, 0, 0)], time);
        var sdk = Route(2, 1400, Now) with { MayBeTruncated = true };
        var component = new RouteComponent([approach, toll], [(0, 1), (1, 2)], 3);
        var bypass = new RouteComponent([approach, toll with { EndNodeUid = 3 }], [(0, 1), (1, 2)], 3);
        await using var playback = new GuidancePlaybackManager(null, new NeverPlay(), () => null,
            cancellationToken: TestContext.Current.CancellationToken);
        var coordinator = new GuidanceCoordinator(playback: playback);
        var tolls = new TollApproachGuidance();
        var spoken = new List<string>();
        coordinator.Queued += speech => spoken.Add(speech.Text);
        void Frame(int sec, RouteSnapshot sample, RouteComponent current, TollGateMap gates, float x, float z = 0)
        {
            var now = Now.AddSeconds(sec);
            var vehicle = new VehicleSnapshot(x, 0, z, -.25, 10, 100, true, false, (ulong)sec, now);
            var data = new GameDataSnapshot(vehicle, sample, RouteAvailability.Available, "test", true);
            coordinator.Observe(data, now, processJourney: false);
            var player = new RouteReferenceStructure(current).Project(x < 0 ? 0 : 1, P(x, z))!;
            tolls.Update(coordinator, data, coordinator.RouteFor(data), gates, player, Vector3.UnitX);
            coordinator.Tick(data, now);
        }

        Frame(0, sdk, component, map, -1100);
        Frame(1, sdk, component, map, -952);
        Frame(2, sdk, component, map, -452);
        var refreshed = new RouteComponent([approach, toll], [(0, 1), (1, 2)], 3);
        var farther = RouteSnapshot.Parse([new(9, 1600, 60), new(1, 200, 20), new(2, 100, 10), new(4, 0, 0)], Now.AddSeconds(3));
        Frame(3, farther, refreshed, Plaza(true, true).Map, -451);
        Assert.Equal(3, spoken.Count);
        var pending = Assert.Single(playback.Pending);
        var unrelatedGates = new TollGateMap([(46,new(0,0,P(500),TollBarrierKind.Manual))]);
        Frame(3, farther, refreshed, TollGateMap.Empty, -451);
        Assert.Equal(pending,Assert.Single(playback.Pending));
        Frame(3, farther, refreshed, unrelatedGates, -451);
        Assert.Equal(pending,Assert.Single(playback.Pending));
        Assert.Equal(3,spoken.Count);
        Frame(4, farther, refreshed, map, -151);
        Frame(5, farther, refreshed, map, -51);
        Frame(6, farther, refreshed, map, 39, 8);
        Assert.Equal(new[]
        {
            NavigationPrompts.Continue(1148),
            NavigationPrompts.AtDistance(ManeuverKind.ApproachTollGate, 1000),
            NavigationPrompts.AtDistance(ManeuverKind.ApproachTollGate, 500),
            NavigationPrompts.AtDistance(ManeuverKind.ApproachTollGate, 200),
            NavigationPrompts.AtDistance(ManeuverKind.ApproachTollGate, 100),
            NavigationPrompts.TollApproachText
        }, spoken);
        Assert.Single(playback.Pending);
        Frame(7, farther, refreshed, unrelatedGates, 55);
        Assert.Contains(coordinator.LatestTriggers,t=>t.Source==TollApproachGuidance.Source && t.Disposition==TriggerDisposition.Ended);
        Assert.Empty(playback.Pending);

        Frame(8, Route(3, 1400, Now.AddSeconds(8)), bypass, map, -400);
        Frame(9, Route(2, 1400, Now.AddSeconds(9)), component, map, -380);
        Assert.Single(playback.Pending);
        Frame(10, Route(3, 1400, Now.AddSeconds(10)), bypass, map, -360);
        Assert.Empty(playback.Pending);
        Assert.Equal(7, spoken.Count);
    }

    [Fact]
    public void FirstPreviewWaitsForThePrecedingRoundaboutExit()
    {
        var (toll, map) = Plaza(bypassRejoins: false);
        var approach = new RouteEdge("approach", 9, 1, [P(-500), P(0)]);
        var sdk = RouteSnapshot.Parse([new(9, 600, 60), new(1, 100, 10), new(2, 0, 0)], Now);
        var component = new RouteComponent([approach, toll], [(0, 1), (1, 2)], 3);
        var reference = new RouteReferenceStructure(component);
        var coordinator = new GuidanceCoordinator();
        var tolls = new TollApproachGuidance();
        var spoken = new List<string>();
        coordinator.Queued += cue => spoken.Add(cue.Text);

        void Frame(int second, float x)
        {
            var now = Now.AddSeconds(second);
            var vehicle = new VehicleSnapshot(x, 0, 0, -.25, 10, 100, true, false, (ulong)second, now);
            var data = new GameDataSnapshot(vehicle, sdk, RouteAvailability.Available, "test", true);
            coordinator.Observe(data, now, processJourney: false);
            var ring = new NavigationManeuver("ring", ManeuverKind.EnterRoundabout, -260 - x, "in", "out")
            { EndDistanceMeters = -212 - x };
            tolls.Update(coordinator, data, coordinator.RouteFor(data), map, reference.Project(0, P(x))!,
                Vector3.UnitX, [ring]);
            coordinator.Tick(data, now);
        }

        Frame(0, -300);
        Frame(1, -212);
        Assert.Empty(spoken);
        Frame(2, -211);
        Assert.Equal([NavigationPrompts.AtDistance(ManeuverKind.ApproachTollGate, 250)], spoken);
    }

    [Fact]
    public async Task UnconfirmedRoutePassageAndPauseLeaveQueuedTollSpeechAlone()
    {
        var (toll,gates)=SingleLanePlaza();
        var other = new RouteEdge("prefab:000000000000002E:0:1", 6, 7, [P(30), P(60)]);
        var nearby = new NearbyMapSnapshot(new TruckLib.ScsMap.Map(), [], [], [])
            { PrefabPaths = [toll, other], TollGates = gates };
        var sdk = RouteSnapshot.Parse([new(1, 200, 20), new(2, 100, 10), new(6, 30, 3), new(7, 0, 0)], Now);
        await using var playback = new GuidancePlaybackManager(null, new NeverPlay(), () => null,
            cancellationToken: TestContext.Current.CancellationToken);
        var coordinator = new GuidanceCoordinator(playback: playback);
        using var runtime = new NavigationRuntime(guidance: coordinator);
        var queued = new List<QueuedGuidanceSpeech>();
        coordinator.Queued += queued.Add;

        Frame(35);
        Assert.Null(runtime.ReferenceProjection);
        Assert.DoesNotContain(queued, cue => cue.Source == TollApproachGuidance.Source);
        Frame(29);
        Assert.NotNull(runtime.ReferenceProjection);
        var pending = Assert.Single(playback.Pending, cue => cue.Source == TollApproachGuidance.Source);
        queued.Clear();
        Frame(35);
        Assert.Null(runtime.ReferenceProjection);
        Assert.DoesNotContain(queued, cue => cue.Source == TollApproachGuidance.Source);
        Assert.Same(pending, Assert.Single(playback.Pending, cue => cue.Source == TollApproachGuidance.Source));
        Frame(29, paused: true);
        Assert.Null(runtime.ReferenceProjection);
        Assert.DoesNotContain(queued, cue => cue.Source == TollApproachGuidance.Source);
        Assert.Same(pending, Assert.Single(playback.Pending, cue => cue.Source == TollApproachGuidance.Source));
        Frame(70);
        Assert.NotNull(runtime.ReferenceProjection);
        Assert.DoesNotContain(playback.Pending, cue => cue.Source == TollApproachGuidance.Source);

        void Frame(float x, bool paused = false)
        {
            var pose = new VehicleSnapshot(x, 0, 0, -.25, 10, 200, true, paused, 1, Now);
            var data = new GameDataSnapshot(pose, sdk, RouteAvailability.Available, "test", true);
            coordinator.Observe(data, Now, processJourney: false);
            runtime.ProcessFrame(data, nearby, Now);
            coordinator.Tick(data, Now);
        }
    }

    [Fact]
    public void TollDependencyRetriesWhenPublishedAndWaitsForAValidProjection()
    {
        var (edge,gates) = SingleLanePlaza();
        var map = new TruckLib.ScsMap.Map();
        const ulong missing = 22;
        var dependency = new MissingMapObjects([new(MapObjectKind.Item,missing)],"missing semaphore removal polygon");
        var incomplete = new TollGateMap([(46,new(0,0,P(500),TollBarrierKind.Manual))],
            new Dictionary<ulong,MissingMapObjects>{{45,dependency}});
        var retries = new ObservedRetries();
        var waiting = new NearbyMapSnapshot(map,[],[],[]) {PrefabPaths=[edge],TollGates=incomplete,Retries=retries};
        var sdk = RouteSnapshot.Parse([new(1,100,10),new(2,0,0)],Now);
        var guidance = new GuidanceCoordinator();
        using var runtime = new NavigationRuntime(guidance:guidance);
        var queued = new List<QueuedGuidanceSpeech>();
        guidance.Queued += item => {if(item.Source==TollApproachGuidance.Source)queued.Add(item);};

        retries.Owner.Adopt(waiting,1);
        Frame(waiting,true);
        Assert.Empty(queued);
        Assert.Equal(1,retries.Waits);
        Assert.Equal(0,retries.CompletedReads);

        var readyMap = new TruckLib.ScsMap.Map();
        readyMap.MapItems.Add(missing,new TruckLib.ScsMap.Road{Uid=missing});
        var ready = waiting with {Map=readyMap,TollGates=gates};
        retries.Owner.Adopt(ready,2);
        Assert.Equal(1,retries.CompletedReads);
        Frame(ready,false);
        Assert.Empty(queued);
        Frame(ready,true);
        Frame(ready,true);
        Assert.Single(queued);

        void Frame(NearbyMapSnapshot window,bool located)
        {
            var pose = new VehicleSnapshot(29,0,0,-.25,10,100,true,false,1,Now);
            var data = new GameDataSnapshot(pose,sdk,sdk.Availability,"test",located);
            guidance.Observe(data,Now,processJourney:false);
            runtime.ProcessFrame(data,window,Now);
            guidance.Tick(data,Now);
        }
    }

    private static (RouteEdge Edge,TollGateMap Gates) SingleLanePlaza()
    {
        var geometry = new NativeLaneGeometry(45, [new(0, P(0), P(100), P(100), P(100), [], [])])
        {
            InputCurveIndices = [0], OutputCurveIndices = [0], Inputs = [new(1, 0, 0, 0)], Outputs = [new(2, 0, 0, 0)]
        };
        var lane = new PrefabLanePath(45, 1, 2, 0, 0, 0, 0, 1, 1, [0], [P(0), P(100)], 100)
            { NativeGeometry = geometry, CurveStartPointIndices = [0] };
        var edge = new RouteEdge("prefab:000000000000002D:0:1", 1, 2, lane.Points) { LanePaths = [lane] };
        var gates = new TollGateMap([(45, new(0, 0, P(48), TollBarrierKind.Manual))]);
        return (edge,gates);
    }

    private sealed class ObservedRetries : IMapRetryScheduler
    {
        public MapRetryCoordinator Owner { get; } = new();
        public long ScopeVersion => Owner.ScopeVersion;
        public int Waits { get; private set; }
        public int CompletedReads { get; private set; }
        public MapQueryOperation<T> Query<T>(string key,Func<MapRetryContext,MapQueryResult<T>> query,
            CancellationToken cancellationToken=default) => Owner.Query(key,query,cancellationToken);
        public MapRetryHandle<T> WaitFor<T>(string key,MissingMapObjects missing,T localValue,
            Func<MapRetryContext,MapQueryResult<T>> query)
        {
            Waits++;
            return Owner.WaitFor(key,missing,localValue,context=>
            {
                var result = query(context);
                if (result.IsSuccess) CompletedReads++;
                return result;
            });
        }
    }

    private sealed class NeverPlay : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file, CancellationToken token) => throw new InvalidOperationException("Unexpected playback.");
    }
}
