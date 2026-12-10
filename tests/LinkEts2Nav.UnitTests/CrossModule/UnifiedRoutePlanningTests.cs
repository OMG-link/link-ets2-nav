using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "RouteTrafficRules")]
[Trait("Interface", "RouteManeuverPlanning")]
public sealed class UnifiedRoutePlanningTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);

    [Fact]
    public void FourHundredRoadReplayKeepsPassagesAndDoesOneLocationAndProjectionPerFrame()
    {
        const int count = 400;
        var map = new TruckLib.ScsMap.Map();
        var roads = new Road[count];
        roads[0] = Road.Add(map, Vector3.Zero, P(100), default);
        for (int i = 1; i < count; i++) roads[i] = roads[i - 1].Append(P((i + 1) * 100));
        var nodes = roads.Select((road, i) => new RouteNode(road.Node.Uid, (count - i) * 100, count - i))
            .Append(new(roads[^1].ForwardNode.Uid, 0, 0)).ToArray();
        var cameras = new[] { Camera("first", 1100), Camera("middle", 21000), Camera("last", 39600) };
        var nearby = new NearbyMapSnapshot(map, cameras, [], [])
            { CameraProjections = Projections(roads, cameras) };

        Assert.Equal(Replay(false), Replay(true));

        string[] Replay(bool trim)
        {
            var guidance = new GuidanceCoordinator();
            var runtime = new NavigationRuntime(guidance: guidance);
            var warnings = new List<string>();
            guidance.Queued += cue => { if (cue.Source == "landmarks") warnings.Add(cue.TriggerId + "|" + cue.Text); };
            for (int i = 0; i < count; i++)
            {
                var time = Now.AddSeconds(i);
                var snapshot = RouteSnapshot.Parse(nodes.Skip(trim ? i : 0), time);
                var data = Pose(snapshot, i * 100 + 20, time);
                guidance.Observe(data, time, processJourney: false);
                var frame = runtime.ProcessFrame(data, nearby, time);
                Assert.Equal(new RoutePlanningWork(1, 1, i == 0 ? 1 : 0), frame.PlanningWork);
                Assert.Equal(i, runtime.ReferenceProjection!.Visit);
                Assert.Same(runtime.ReferenceProjection.Structure.Route, runtime.CameraQuery!.Path);
                guidance.Tick(data, time);
            }
            Assert.Equal(1, runtime.StructureBuildCount);
            Assert.Equal(6, warnings.Count);
            return warnings.ToArray();
        }
    }

    [Fact]
    public void LosingTheSdkVisitAnchorWaitsUntilTheOriginalAxisReturns()
    {
        var a=new RouteEdge("first",1,2,[P(0),P(300)]);
        var b=new RouteEdge("bridge",2,3,[P(300),P(600)]);
        var c=new RouteEdge("last",3,4,[P(600),P(900)]);
        var initial=new RouteComponent([a],[(0,1)],4);
        var disconnected=new RouteComponent([c],[(2,3)],4);
        var joined=new RouteComponent([a,b,c],[(0,1),(1,2),(2,3)],4);
        var progress=new NavigationRouteProgress();
        AlignedNavigationFrame? Align(RouteComponent component,int visit,float position,long[] ids,long generation)
        {
            var reference=new RouteReferenceStructure(component);
            var projection=reference.Project(visit,P(position))! with{PassageIds=ids};
            var structure=new NavigationStructurePlan(component,[],[],[],reference.Starts[^1],false,double.PositiveInfinity);
            return progress.TryAlign("s",generation,component,structure,projection.Along,true,false,projection,true);
        }
        var first=Align(initial,0,100,[301],1)!;
        Assert.Equal(100,first.PlayerAlong,3);
        Assert.Null(Align(disconnected,0,750,[303],2));
        Assert.Null(Align(disconnected,0,780,[303],3));
        var resumed=Align(joined,2,780,[301,302,303],4)!;
        Assert.Equal(first.CoordinateFrame,resumed.CoordinateFrame);
        Assert.Equal(780,resumed.PlayerAlong,3);
    }

    [Fact]
    public void CameraMapRetryReplansOnlyTheMissingWarningOnTheNextValidPosition()
    {
        var map = new TruckLib.ScsMap.Map();
        var first = Road.Add(map, P(0), P(300), default);
        var second = first.Append(P(600));
        var ready = Camera("ready",260);
        var waiting = Camera("waiting",505);
        var projections = Projections([first],[ready]);
        var missing = new MapObjectKey(MapObjectKind.Item,123);
        projections.Pending.Add(second.Uid,new([missing],"camera association source"));
        var retries = new MapRetryCoordinator();
        var waits = new CameraProjectionWaits(retries);
        var initial = new NearbyMapSnapshot(map,[ready,waiting],[],[]) {CameraProjections=projections,Retries=retries};
        waits.BeforeAdopt(initial);
        retries.Adopt(initial,1);
        waits.AfterAdopt(initial);
        using var retry = retries.Query<CameraProjectionIndex>($"camera-projection:{second.Uid:X16}",
            _=>throw new InvalidOperationException("The camera publisher must register this retry.")).Retry!;
        var route = RouteSnapshot.Parse([new(first.Node.Uid,600,60),new(second.Node.Uid,300,30),
            new(second.ForwardNode.Uid,0,0)],Now);
        var guidance = new GuidanceCoordinator();
        using var runtime = new NavigationRuntime(guidance:guidance);
        var queued = new List<QueuedGuidanceSpeech>();
        guidance.Queued += speech => {if(speech.Source=="landmarks")queued.Add(speech);};

        Tick(initial,Pose(route,100,Now));
        Assert.Contains("ready",Assert.Single(queued).EventId);
        Assert.False(retry.Capture().Result.IsSuccess);

        map.MapItems.Add(missing.Uid,new Road{Uid=missing.Uid});
        var full = initial with {CameraProjections=Projections([first,second],[ready,waiting])};
        waits.BeforeAdopt(full);
        retries.Adopt(full,2);
        Assert.Same(full.CameraProjections,retry.Capture().Result.Value);
        waits.AfterAdopt(full);
        var invalid = Pose(route,120,Now) with {IsVehicleUsable=false};
        Tick(full,invalid);
        Assert.Single(queued);
        Tick(full,Pose(route,270,Now));
        var afterRetry = Assert.Single(queued.Where(cue=>cue.EventId.Contains("waiting",StringComparison.Ordinal)));
        Assert.Contains("waiting",afterRetry.EventId);
        Assert.Equal(2,queued.Count);

        void Tick(NearbyMapSnapshot window,GameDataSnapshot frame)
        {
            guidance.Observe(frame,Now,processJourney:false);
            runtime.ProcessFrame(frame,window,Now);
            guidance.Tick(frame,Now);
        }
    }

    [Fact]
    public async Task CameraGapKeepsPendingUntilPassingTheSharedActionPoint()
    {
        var map = new TruckLib.ScsMap.Map();
        var first = Road.Add(map, P(0), P(300), default);
        var second = first.Append(P(600));
        var camera = Camera("camera", 505);
        var full = new NearbyMapSnapshot(map, [camera], [], []) { CameraProjections = Projections([first, second], [camera]) };
        var gap = full with { CameraProjections = Projections([first], []) };
        var route = RouteSnapshot.Parse([new(first.Node.Uid, 600, 60), new(second.Node.Uid, 300, 30), new(second.ForwardNode.Uid, 0, 0)], Now);
        await using var player = new GuidancePlaybackManager(null, new NoDevice(), () => null,
            cancellationToken: TestContext.Current.CancellationToken);
        var guidance = new GuidanceCoordinator(playback: player);
        var runtime = new NavigationRuntime(guidance: guidance);

        var initial = Tick(full, 100);
        var before = Assert.Single(initial.Cameras);
        Assert.Equal(400, before.RoadDistanceMeters!.Value, 3);
        string id = Assert.Single(Landmarks().Sequences).Id;
        Assert.Contains(player.Pending, cue => cue.SequenceId == id);
        var waiting = Tick(gap, 200);
        Assert.Contains("等待", Assert.Single(waiting.Cameras).Decision);
        Assert.Empty(Landmarks().Sequences);
        Assert.Contains(player.Pending, cue => cue.SequenceId == id);
        var resumed = Tick(full, 400);
        Assert.Equal(before.VisitId, Assert.Single(resumed.Cameras).VisitId);
        Assert.Equal(id, Assert.Single(Landmarks().Sequences).Id);
        Tick(full, 500);
        Assert.False(Assert.Single(Landmarks().Sequences).Ended);
        Tick(full, 501);
        Assert.True(Assert.Single(Landmarks().Sequences).Ended);
        Assert.DoesNotContain(player.Pending, cue => cue.SequenceId == id);
        Assert.Equal(1, runtime.StructureBuildCount);
        Assert.Equal(3, runtime.CameraStructureBuildCount);

        GuidanceSourcePlan Landmarks() => Assert.Single(guidance.Timeline.Sources, source => source.Source == "landmarks");
        NavDiagnosticSnapshot Tick(NearbyMapSnapshot window, float z)
        {
            var data = Pose(route, z, Now);
            guidance.Observe(data, Now, processJourney: false);
            var frame = runtime.ProcessFrame(data, window, Now);
            guidance.Tick(data, Now);
            return frame;
        }
    }

    [Fact]
    public void OffsetRoadMapsSignBySampleAndSharesMileageWithCameraAndNavigation()
    {
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, P(0), P(100), default);
        var center = new RouteEdge(road.Uid.ToString("X16"), road.Node.Uid, road.ForwardNode.Uid, [P(0), P(40), P(100)]);
        Vector3[] lane = [new(-3, 0, 0), new(3, 0, 40), new(3, 0, 100)];
        var camera = Camera("curve", 95) with { MonitoredPosition = new(3, 0, 95) };
        var cameraIndex = new CameraProjectionIndex();
        cameraIndex.Add(CameraProjectionIndex.BuildPassage([new(center, 0, 0, lane, true, [])], [camera]));
        var sign = new LimitSign("urban-40", P(30), Vector3.UnitZ, true, new(SetKph: 40, Urban: true));
        var owned = OwnedSignProjector.Build(center, true, [(sign, new(true, -1, 0, .75, P(30), Vector3.UnitZ, 0))]);
        var context = new RoadSpeedContext(center, "motorway") { Country = "test" };
        var limits = new RoadTrafficRuleData(new Dictionary<ulong, RoadSpeedContext> { [road.Uid] = context }, [sign], [],
            new Dictionary<string, TruckSpeedLimit> { ["test/motorway"] = new(90, 60, 90) }, "test")
        {
            SignProjections = new(new Dictionary<LimitEdgeKey, DirectedSignEvents> { [LimitEdgeKey.Of(center)] = owned },
                new Dictionary<LimitEdgeKey, RoadSpeedContext?> { [LimitEdgeKey.Of(center)] = context }, fixedStations: true),
            RegionIndex = new([])
        };
        var snapshot = new NearbyMapSnapshot(map, [camera], [], []) { CameraProjections = cameraIndex, RoadTrafficRules = limits };
        var route = RouteSnapshot.Parse([new(road.Node.Uid, 100, 10), new(road.ForwardNode.Uid, 0, 0)], Now);
        var guidance = new GuidanceCoordinator();
        var runtime = new NavigationRuntime(guidance: guidance);
        var data = Pose(route, 20, Now);
        guidance.Observe(data, Now, processJourney: false);
        var unknown = runtime.ProcessFrame(data, snapshot with { RoadTrafficRules = RoadTrafficRuleData.Empty }, Now);
        var unknownCamera = Assert.Single(unknown.Cameras);
        Assert.Null(unknownCamera.SpeedLimitKph);
        var unknownPlan = Assert.Single(guidance.Timeline.Sources, source => source.Source == "landmarks");
        Assert.All(unknownPlan.Triggers, trigger => Assert.Null(trigger.Content?.Camera?.SpeedLimitKph));
        var frame = runtime.ProcessFrame(data, snapshot, Now);
        var mark = Assert.Single(frame.Cameras);
        double curved = Math.Sqrt(1636);
        Assert.Equal(curved / 2, runtime.ReferenceProjection!.Along, 5);
        Assert.Equal(curved / 2 + 50, mark.RoadDistanceMeters!.Value, 5);
        Assert.Equal(40, mark.SpeedLimitKph);
        Assert.Equal(unknownCamera.VisitId, mark.VisitId);
        var knownPlan = Assert.Single(guidance.Timeline.Sources, source => source.Source == "landmarks");
        Assert.All(knownPlan.Triggers, trigger => Assert.Equal(40, trigger.Content?.Camera?.SpeedLimitKph));
        Assert.Equal(new RoutePlanningWork(1, 1, 0), frame.PlanningWork);
        Assert.Equal(curved / 2 + 60, frame.Navigation!.Next!.DistanceMeters, 5);
        var city = Assert.Single(guidance.Timeline.Sources, source => source.Source == CityEntryEventBuilder.Kind);
        Assert.Equal(curved * .75, Assert.Single(city.Events).AlongMeters, 5);
        Assert.Same(lane, runtime.ReferenceProjection.Structure.Route[0].Points);
    }

    [Fact]
    public void PrefabUsesTheFirstShortestPathAndDoesNotCountTheCurveSeam()
    {
        Vector3[] first = [P(0), P(30), new(10, 0, 30), new(10, 0, 70)];
        Vector3[] tie = [P(0), P(30), new(-10, 0, 30), new(-10, 0, 70)];
        Vector3[] longer = [P(0), new(13, 0, 30), new(15, 0, 30), new(15, 0, 70)];
        PrefabLanePath Lane(int slot, Vector3[] points, double length) => new(1, 10, 11, slot, slot,
            slot, slot, 3, 3, [0, 1], points, length) { RecordedSegmentStarts = [2] };
        var original = new RouteEdge("prefab:0000000000000001:0:1", 10, 11, longer)
        {
            SegmentStarts = [2],
            LanePaths = [Lane(0, longer, Math.Sqrt(1069) + 40), Lane(1, first, 70), Lane(2, tie, 70)]
        };
        var map = new NearbyMapSnapshot(new TruckLib.ScsMap.Map(), [], [], []);
        var reference = RouteReferenceStructure.Reference(map, original);
        Assert.Same(first, reference.Points);
        var route = new RouteReferenceStructure([reference]);
        Assert.Equal(70, route.Starts[1]);
        var camera = Camera("prefab", 65) with { MonitoredPosition = new(10, 0, 65) };
        var projections = new CameraProjectionIndex();
        projections.Add(CameraProjectionIndex.BuildPassage(LaneGeometry.PrefabLanes([original]).ToArray(), [camera]));
        var placement = route.Project(0, new(-10, 0, 50))!;
        var query = new CameraRouteStructure(projections, route).From(placement)!;
        var target = Assert.Single(query.Events);
        Assert.Equal(new Vector3(10, 0, 50), placement.Point);
        Assert.Equal(50, placement.Along);
        Assert.Equal(60, target.Along);
        Assert.Same(reference, target.Passage);
    }

    [Theory]
    [InlineData("ahead")]
    [InlineData("passed")]
    [InlineData("unlocated")]
    public void RerouteRebuildsTheSharedCameraPassageAndWithdrawsTheAbandonedBranch(string position)
    {
        var map = new TruckLib.ScsMap.Map();
        var common = Road.Add(map, P(0), P(300), default);
        var old = common.Append(P(700));
        var alternative = Road.Add(map, P(300), new(200, 0, 700), default);
        alternative.Node = common.ForwardNode;
        var retained = Camera("common", 160);
        var removed = Camera("abandoned", 575);
        CameraObservation[] cameras = [retained, removed];
        var nearby = new NearbyMapSnapshot(map, cameras, [], []) { CameraProjections = Projections([common, old, alternative], cameras) };
        var guidance = new GuidanceCoordinator();
        var runtime = new NavigationRuntime(guidance: guidance);
        var queued = new List<string>();
        guidance.Queued += cue => { if (cue.Source == "landmarks") queued.Add(cue.TriggerId); };
        string first = Assert.Single(Tick(old).Cameras, camera => camera.Id == retained.Id).VisitId!;
        Assert.Single(queued, id => id.Contains("common", StringComparison.Ordinal));
        var rerouted = Tick(alternative,position);
        if(position!="ahead")
        {
            Assert.Single(queued,id=>id.Contains("common",StringComparison.Ordinal));
            if(position=="passed")return;
            rerouted=Tick(alternative);
        }
        Assert.NotEqual(first, Assert.Single(rerouted.Cameras, camera => camera.Id == retained.Id).VisitId);
        Assert.Equal(85,Assert.Single(rerouted.Cameras,camera=>camera.Id==retained.Id).RoadDistanceMeters!.Value,3);
        Assert.DoesNotContain(rerouted.Cameras, camera => camera.Id == removed.Id && camera.VisitId is not null);
        Assert.Equal(2,queued.Count(id=>id.Contains("common",StringComparison.Ordinal)));
        var plan = Assert.Single(guidance.Timeline.Sources, source => source.Source == "landmarks");
        Assert.DoesNotContain(plan.Events, landmark => landmark.Id.Contains(removed.Id, StringComparison.Ordinal));

        var fresh = new GuidanceCoordinator();
        using var freshRuntime = new NavigationRuntime(guidance:fresh);
        var newFrame = Frame(alternative,"ahead");
        fresh.Observe(newFrame,Now,processJourney:false);
        var freshResult = freshRuntime.ProcessFrame(newFrame,nearby,Now);
        fresh.Tick(newFrame,Now);
        Assert.Equal(freshRuntime.ReferenceProjection!.Along,runtime.ReferenceProjection!.Along,6);
        Assert.Equal(freshResult.Navigation!.Upcoming,rerouted.Navigation!.Upcoming);
        Assert.Equal(fresh.Diagnostic.SequenceEnds.Select(end=>end.RemainingMeters),
            guidance.Diagnostic.SequenceEnds.Select(end=>end.RemainingMeters));

        GameDataSnapshot Frame(Road exit,string placement)
        {
            var route = RouteSnapshot.Parse([new(common.Node.Uid, 700, 70), new(common.ForwardNode.Uid, 400, 40),
                new(exit.ForwardNode.Uid, 0, 0)], Now);
            var frame = Pose(route, placement=="passed"?200:70, Now);
            return placement=="unlocated"?frame with {Vehicle=frame.Vehicle! with {X=2500}}:frame;
        }

        NavDiagnosticSnapshot Tick(Road exit,string placement="ahead")
        {
            var snapshot = Frame(exit,placement);
            guidance.Observe(snapshot, Now, processJourney: false);
            var result = runtime.ProcessFrame(snapshot, nearby, Now);
            guidance.Tick(snapshot, Now);
            return result;
        }
    }

    [Fact]
    public void RefreshingEarlierGeometryKeepsTheCurrentPassageAndAlignsItsNewMileage()
    {
        var map = new TruckLib.ScsMap.Map();
        var first = Road.Add(map, P(0), P(300), default);
        var second = first.Append(P(600));
        var camera = Camera("retained", 505);
        var initial = new NearbyMapSnapshot(map, [camera], [], []) { CameraProjections = Projections([first, second], [camera]) };
        var updated = Projections([second], [camera]);
        var raw = new RouteEdge(first.Uid.ToString("X16"), first.Node.Uid, first.ForwardNode.Uid, [P(0), P(300)]);
        var longer = raw with { Points = [P(0), new(40, 0, 150), P(300)] };
        updated.Add(new(longer, []));
        var refreshed = initial with { CameraProjections = updated, NativeGraph = new([raw], []) };
        var route = RouteSnapshot.Parse([new(first.Node.Uid, 600, 60), new(second.Node.Uid, 300, 30), new(second.ForwardNode.Uid, 0, 0)], Now);
        var guidance = new GuidanceCoordinator();
        using var runtime = new NavigationRuntime(guidance: guidance);
        var data = Pose(route, 350, Now);
        guidance.Observe(data, Now, processJourney: false);
        var before = Assert.Single(runtime.ProcessFrame(data, initial, Now).Cameras);
        var after = Assert.Single(runtime.ProcessFrame(data, refreshed, Now).Cameras);
        Assert.Equal(before.VisitId, after.VisitId);
        Assert.Equal(before.ReferenceAlongMeters, after.ReferenceAlongMeters);
        Assert.Equal(150, after.RoadDistanceMeters!.Value, 5);
        Assert.True(runtime.ReferenceProjection!.Along > 350);
    }

    [Fact]
    public void NoSdkRouteUsesTheUniqueForwardPassage()
    {
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, P(0), P(700), default);
        var camera = Camera("local", 505);
        var nearby = new NearbyMapSnapshot(map, [camera], [], []) { CameraProjections = Projections([road], [camera]) };
        var guidance = new GuidanceCoordinator();
        var runtime = new NavigationRuntime(guidance: guidance);
        var data = Pose(RouteSnapshot.Parse([], Now), 100, Now);
        guidance.Observe(data, Now, processJourney: false);
        var first = runtime.ProcessFrame(data, nearby, Now);
        Assert.Equal(400, Assert.Single(first.Cameras).RoadDistanceMeters!.Value, 3);
        Assert.Equal(1, runtime.CameraStructureBuildCount);
    }

    private sealed class NoDevice : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file, CancellationToken cancellationToken) => throw new InvalidOperationException("No playback was expected.");
    }

    [Fact]
    public void RepeatedRoadPassagesGetSeparateCameraEventsAtTheirOwnStations()
    {
        var road = new RouteEdge("A", 10, 11, [P(0), P(300)]);
        var back = new RouteEdge("B", 11, 10, [P(300), P(0)]);
        var physical = new RouteComponent([road, back, road], [(0, 1), (1, 2), (2, 3)], 4);
        var index = new CameraProjectionIndex();
        var camera = Camera("repeat", 205);
        index.Add(CameraProjectionIndex.BuildPassage([new(road, 0, 0, road.Points, true, [])], [camera]));
        index.Add(new(back, []));
        var reference = new RouteReferenceStructure(physical);
        var cameras = new CameraRouteStructure(index, reference);
        var ingress = new[] { new RouteNode(10, 900, 90), new RouteNode(11, 600, 60), new RouteNode(10, 300, 30), new RouteNode(11, 0, 0) };
        var stable = NavigationRouteState.Empty.Accept(RouteSnapshot.Parse(ingress, Now));
        var ids = new SdkPassageIdentity();
        var initial = ids.Update(physical, 0, stable);
        var first = cameras.From(reference.Project(0, P(40))!)!;
        Assert.Equal(new[] { 200d, 800d }, first.Events.Select(target => target.Along));
        Assert.NotEqual(initial[first.Events[0].Visit], initial[first.Events[1].Visit]);

        stable = stable.Accept(RouteSnapshot.Parse(ingress.Skip(2), Now));
        Assert.Equal(2, stable.CurrentNodeIndex);
        Assert.Same(initial, ids.Update(physical, 2, stable));
        var later = cameras.From(reference.Project(2, P(40))!)!;
        Assert.Equal(160, Assert.Single(later.Events).Along - later.Along);
    }

    private static GameDataSnapshot Pose(RouteSnapshot route, float z, DateTimeOffset time)
        => new(new(0, 0, z, .5, 15, 1000, true, false, 1, time) { CurrentSpeedLimitKph = 80 },
            route, route.Availability, "shared-planning", true);

    private static CameraObservation Camera(string id, float z)
        => new(id, P(z), P(z), Vector3.UnitZ, true, "/test.pmd", "speedcam.test")
            { TriggerDistanceMeters = 5, ActivePartVerified = true };

    private static CameraProjectionIndex Projections(IEnumerable<Road> roads, IReadOnlyList<CameraObservation> cameras)
    {
        var index = new CameraProjectionIndex();
        foreach (var road in roads)
        {
            var points = new[] { road.Node.Position, road.ForwardNode.Position };
            var edge = new RouteEdge(road.Uid.ToString("X16"), road.Node.Uid, road.ForwardNode.Uid, points);
            index.Add(CameraProjectionIndex.BuildPassage([new(edge, 0, 0, points, true, [])], cameras));
        }
        return index;
    }

    private static Vector3 P(float z) => new(0, 0, z);
}
