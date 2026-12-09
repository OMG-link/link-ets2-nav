using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
using GameMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.UnitTests;

public sealed partial class WarningPipelineTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public async Task NoNavigationCameraEndsOnlyAfterCrossingItsRealMonitoringPoint()
    {
        var map=new GameMap();AddRoad(map,Point(0),Point(800));
        var nearby=Nearby(map,Camera());var empty=RouteSnapshot.Parse([],Now);
        await using var playback=new GuidancePlaybackManager(null,new NeverPlayer(),()=>null);
        var guidance=new GuidanceCoordinator(playback:playback);
        var pipeline=new WarningPipeline(guidance:guidance);
        void Step(double x)
        {
            var data=Data(empty,Vehicle(x));guidance.Observe(data,Now);
            pipeline.Process(data,nearby,Now);guidance.Tick(data,Now);
        }
        Step(50);Assert.Single(playback.Pending);
        Step(348);Assert.Single(playback.Pending);
        Step(349);Assert.Single(playback.Pending);
        Step(350);Assert.Empty(playback.Pending);
        Assert.Contains(guidance.Diagnostic.LatestTriggers,t=>t.Disposition==LinkEts2Nav.Core.Guidance.TriggerDisposition.Ended);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void VerifiedForwardCameraOnActualNavigationRoadWarnsOnlyOnce()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        var pipeline = announcer;
        var nearby = Nearby(map, Camera());
        var data = Data(Route(road));
        pipeline.Process(data, nearby, Now);
        pipeline.Process(data, nearby, Now);
        var warning = Assert.Single(announcer.Queued);
        Assert.StartsWith("landmark:camera:", warning.EventId);
        Assert.Equal(WarningDistanceKind.Road,Assert.Single(announcer.Guidance.Timeline.Sources.Single(s=>s.Source=="landmarks").Events).DistanceKind);
        Assert.InRange(Assert.Single(announcer.Latest!.Cameras).RoadDistanceMeters??Assert.Single(announcer.Latest.Cameras).DistanceMeters, 298.99, 299.01);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void CandidateOutsideThresholdDoesNotWarnUntilEnteringRange()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(800));
        var announcer = new RecordedWarningPipeline();
        var pipeline = announcer;
        var nearby = Nearby(map, Camera(position: Point(549)));
        var route = Route(road);
        pipeline.Process(Data(route, Vehicle(x: 40)), nearby, Now);
        Assert.Empty(announcer.Queued);
        pipeline.Process(Data(route, Vehicle(x: 50)), nearby, Now);
        Assert.Single(announcer.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void InactiveLocatorNeverProducesAudioEvenWhenItLooksForward()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        var diagnostic = announcer.Process(Data(Route(road)),
            Nearby(map, Camera(verified: false)), Now);
        Assert.Empty(announcer.Queued);
        Assert.False(Assert.Single(diagnostic.Cameras).DirectionVerified);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void VerifiedButUnknownDirectionCannotWarn()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(Route(road)), Nearby(map, Camera(direction: Vector3.Zero)), Now);
        Assert.Empty(announcer.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void OppositeFacingMonitoringDirectionDoesNotWarn()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(Route(road)), Nearby(map, Camera(direction: -Vector3.UnitX)), Now);
        Assert.Empty(announcer.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void ExplicitNoRouteAllowsSameRoadUnavoidableCamera()
    {
        var map = new GameMap();
        AddRoad(map, Point(0), Point(500));
        var noRoute = RouteSnapshot.Parse([], Now);
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(noRoute), Nearby(map, Camera()), Now);
        Assert.Single(announcer.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void NearbyCameraOnParallelNonRouteRoadCannotProduceAudio()
    {
        var map = new GameMap();
        var routeRoad = AddRoad(map, Point(0), Point(500));
        AddRoad(map, Point(0, 8), Point(500, 8));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(Route(routeRoad)),
            Nearby(map, Camera(position: Point(349, 8))), Now);
        Assert.Empty(announcer.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Theory]
    [InlineData(RouteAvailability.Unknown)]
    [InlineData(RouteAvailability.Invalid)]
    [InlineData(RouteAvailability.Stale)]
    public void UnavailableRouteCannotBecomeNoRouteFallback(RouteAvailability availability)
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        var data = Data(Route(road)) with { RouteAvailability = availability };
        announcer.Process(data, Nearby(map, Camera()), Now);
        Assert.Empty(announcer.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void NewSectorMapRebuildsRoadGeometryWithoutRepeatingSameEncounter()
    {
        var firstMap = new GameMap();
        var firstRoad = AddRoad(firstMap, Point(0), Point(500));
        var secondMap = new GameMap();
        foreach(var node in firstMap.Nodes)secondMap.Nodes.Add(node.Key,node.Value);
        foreach(var item in firstMap.MapItems)secondMap.MapItems.Add(item.Key,item.Value);
        var announcer = new RecordedWarningPipeline();
        var pipeline = announcer;
        pipeline.Process(Data(Route(firstRoad)), Nearby(firstMap, Camera()), Now);
        var cameras=Nearby(secondMap,Camera(),Camera(id:"new-camera",position:Point(475)));
        pipeline.Process(Data(Route(firstRoad)), cameras, Now);
        Assert.Single(announcer.Queued); // The later same-kind preview waits for the first camera's end.
        pipeline.Process(Data(Route(firstRoad),Vehicle(350)),cameras,Now);
        Assert.Equal(["camera", "new-camera"], announcer.Queued.Select(warning => warning.EventId.Split(':')[1]));
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void NewGameSessionRearmsPreviouslyWarnedCamera()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        var pipeline = announcer;
        var route = Route(road);
        var nearby = Nearby(map, Camera());
        pipeline.Process(Data(route), nearby, Now);
        pipeline.Process(Data(route, session: "loaded-session"), nearby, Now);
        Assert.Equal(2, announcer.Queued.Count);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void VehicleOnParallelNonRouteRoadCannotBorrowNearbyRouteGeometry()
    {
        var map = new GameMap();
        var routeRoad = AddRoad(map, Point(0), Point(500));
        AddRoad(map, Point(0, 8), Point(500, 8));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(Route(routeRoad), Vehicle() with { Z = 8 }),
            Nearby(map, Camera()), Now);
        Assert.Empty(announcer.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void VerifiedFutureRouteChunkUsesDirectDistanceWhenPrefabGeometryIsUnknown()
    {
        var map = new GameMap();
        var first = AddRoad(map, Point(0), Point(200));
        var second = AddRoad(map, Point(250), Point(500));
        var route = RouteSnapshot.Parse([new(first.Node.Uid, 500, 25), new(first.ForwardNode.Uid, 300, 15),
            new(second.Node.Uid, 250, 12), new(second.ForwardNode.Uid, 0, 0)], Now);
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(route), Nearby(map, Camera()), Now);
        var warning = Assert.Single(announcer.Queued);
        Assert.Equal(WarningDistanceKind.Euclidean,Assert.Single(announcer.Guidance.Diagnostic.LatestTriggers).Event.DistanceKind);
        Assert.InRange(Assert.Single(announcer.Latest!.Cameras).RoadDistanceMeters??Assert.Single(announcer.Latest.Cameras).DistanceMeters, 298.99, 299.01);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void NoRouteUniquelyConnectedRoadChainUsesRoadDistance()
    {
        var map = new GameMap();
        var first = AddRoad(map, Point(0), Point(200));
        first.Append(Point(500));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(RouteSnapshot.Parse([], Now)), Nearby(map, Camera()), Now);
        Assert.Single(announcer.Queued);
        Assert.Equal(WarningDistanceKind.Road,Assert.Single(announcer.Guidance.Diagnostic.LatestTriggers).Event.DistanceKind);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void NoRouteCannotUseDirectDistanceAcrossUnconnectedGap()
    {
        var map = new GameMap();
        AddRoad(map, Point(0), Point(200));
        AddRoad(map, Point(250), Point(500));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(RouteSnapshot.Parse([], Now)), Nearby(map, Camera()), Now);
        Assert.Empty(announcer.Queued);
    }
}
