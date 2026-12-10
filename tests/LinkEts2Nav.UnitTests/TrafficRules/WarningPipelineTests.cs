using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
using GameMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.UnitTests;

public sealed partial class WarningPipelineTests
{
    private sealed class NeverPlayer:IGuidanceAudioPlayer
    {public Task PlayAsync(string file,CancellationToken token)=>throw new InvalidOperationException("No fallback audio is configured.");}

    private static readonly DateTimeOffset Now = new(2026, 11, 6, 0, 0, 0, TimeSpan.Zero);
    private static Vector3 Point(float x, float z = 0, float y = 0) => new(x, y, z);
    private static Road AddRoad(GameMap map, Vector3 start, Vector3 end) =>
        Road.Add(map, start, end, default);

    private static CameraObservation Camera(string id = "camera", bool verified = true,
        Vector3? position = null, Vector3? direction = null) =>
        new(id, position ?? Point(349), position ?? Point(349), direction ?? Vector3.UnitX,
            verified, "/model/test_camera.pmd", "speedcam.test");

    private static NearbyMapSnapshot Nearby(GameMap map, params CameraObservation[] cameras) =>
        new(map,cameras,[],[]){CameraProjections=CameraProjections(map,cameras)};

    private static CameraProjectionIndex CameraProjections(GameMap map,IReadOnlyList<CameraObservation> cameras)
    {
        var index=new CameraProjectionIndex();
        using var paths=new RoadPathSource(map);
        foreach(var edge in paths.GetNavigationGraph())
        {
            var events=new List<CameraPassageEvent>();
            foreach(var camera in cameras.Where(camera=>camera.DirectionVerified))
            {
                if(RouteGeometry.ProjectOnEdge(edge,camera.MonitoredPosition) is not {} station)continue;
                var tangent=edge.Points[station.Segment+1]-edge.Points[station.Segment];
                var position=Vector3.Lerp(edge.Points[station.Segment],edge.Points[station.Segment+1],(float)station.Fraction);
                if(Vector3.Distance(position,camera.MonitoredPosition)>.1f||Vector3.Dot(tangent,camera.TravelDirection)<=0)continue;
                var hit=new CameraCrossing(position,station.Along,station.Segment,station.Fraction);
                events.Add(new(camera,hit,CameraActionPoint.AtEntry(hit)));
            }
            index.Add(new(edge,events));
        }
        return index;
    }

    private static VehicleSnapshot Vehicle(double x = 50, DateTimeOffset? received = null) =>
        new(x, 0, 0, .75, 20, 1000, true, false, 100, received ?? Now);

    private static RouteSnapshot Route(Road road) => RouteSnapshot.Parse(
        [new RouteNode(road.Node.Uid, 500, 25), new RouteNode(road.ForwardNode.Uid, 0, 0)], Now);

    private static GameDataSnapshot Data(RouteSnapshot route, VehicleSnapshot? vehicle = null,
        string session = "session") => new(vehicle ?? Vehicle(), route, route.Availability, session, true);

    private sealed class PlanProbe : IWarningPlanner
    {
        public bool Updated { get; private set; }
        public bool Cleared { get; private set; }

        public void UpdatePlan(WarningSnapshot? snapshot, IReadOnlyList<PlannedCameraWarning> plans, DateTimeOffset now) =>
            Updated = true;

        public void ClearPlan() => Cleared = true;
    }

    private static void AssertWarningSuspended(VehicleSnapshot vehicle)
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var planner = new PlanProbe();
        var result = new NavigationRuntime(warnings:new(planner)).ProcessFrame(Data(Route(road), vehicle), Nearby(map, Camera()), Now);
        Assert.True(planner.Cleared);
        Assert.False(planner.Updated);
        Assert.Null(result.LastWarning);
    }

    [Trait("Group", "TrafficRules")]
    [Fact]
    public void StaleVehicleSampleCannotTriggerEvenIfCallerMarkedItUsable() =>
        AssertWarningSuspended(Vehicle(received: Now.AddSeconds(-3)));

    [Trait("Group", "TrafficRules")]
    [Fact]
    public void PausedStoreSnapshotCannotTrigger() => AssertWarningSuspended(Vehicle() with { Paused = true });

    [Trait("Group", "TrafficRules")]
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

    [Trait("Group", "TrafficRules")]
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

    [Trait("Group", "TrafficRules")]
    [Fact]
    public void VerifiedButUnknownDirectionCannotWarn()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(Route(road)), Nearby(map, Camera(direction: Vector3.Zero)), Now);
        Assert.Empty(announcer.Queued);
    }

    [Trait("Group", "TrafficRules")]
    [Fact]
    public void OppositeFacingMonitoringDirectionDoesNotWarn()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        var announcer = new RecordedWarningPipeline();
        announcer.Process(Data(Route(road)), Nearby(map, Camera(direction: -Vector3.UnitX)), Now);
        Assert.Empty(announcer.Queued);
    }

    [Trait("Group", "TrafficRules")]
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

    [Trait("Group", "TrafficRules")]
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
}
