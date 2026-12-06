using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.UnitTests;

public sealed class SignComponentV2Tests
{
    private static Vector3 P(float x, float y = 0, float z = 0) => new(x, y, z);
    private static SignPosition Sign(Vector3 position, Vector3? direction = null) => new(new(9), position, direction ?? Vector3.UnitX);

    [Fact]
    public void ReferencesInterpolateWithinSegmentsAndKeepPhysicalEndpoints()
    {
        var geometry = new SignOwnershipGeometry([new([P(0), P(10, 10)])]);
        var reference = Assert.IsType<SignReference>(geometry.Reference(Sign(P(5, 5, 2))));
        Assert.Equal(.5, reference.Fraction);
        Assert.Equal(P(5, 5), reference.Position);
        Assert.Equal(P(10, 10), geometry.Reference(Sign(P(14, 10)))!.Value.Position);
        Assert.NotNull(geometry.Reference(Sign(P(-1, -1.6f))));
        Assert.Null(geometry.Reference(Sign(P(-1, MathF.BitDecrement(-1.6f)))));
        Assert.NotNull(geometry.Reference(Sign(P(11, 15.5f))));
        Assert.Null(geometry.Reference(Sign(P(11, MathF.BitIncrement(15.5f)))));
        Assert.Null(geometry.Reference(Sign(P(31, 10))));
    }

    [Fact]
    public void UsesDifferentAngularThresholdsAndGivesFullAngleCreditInsideTheHalfRoad()
    {
        var geometry = new SignOwnershipGeometry([new([P(0), P(30)],
            Left: [P(0, z: -3), P(30, z: -3)], Right: [P(0, z: 3), P(30, z: 3)])]);
        Vector3 Heading(float degrees)
        {
            double radians = degrees * Math.PI / 180;
            return P((float)Math.Cos(radians), z: (float)Math.Sin(radians));
        }

        Assert.NotNull(geometry.Reference(Sign(P(15, z: 5), Heading(-50))));
        Assert.Null(geometry.Reference(Sign(P(15, z: 5), Heading(-51))));
        Assert.NotNull(geometry.Reference(Sign(P(15, z: 5), Heading(20))));
        Assert.Null(geometry.Reference(Sign(P(15, z: 5), Heading(21))));
        Assert.Equal(20, geometry.Reference(Sign(P(15), Heading(80)))!.Value.Score);
        Assert.Null(geometry.Reference(Sign(P(15), -Vector3.UnitX)));
        Assert.True(geometry.WithinRoadRadius(P(15, z: 15.5f)));
        Assert.False(geometry.WithinRoadRadius(P(15, z: MathF.BitIncrement(15.5f))));
    }

    [Fact]
    public void MaximizesWithinComponentsAndMinimizesAcrossComponentsInNaturalOrder()
    {
        var a = new SignComponentShape(1, [[P(0, z: 8), P(20, z: 8)], [P(0), P(20)]]);
        var b = new SignComponentShape(2, [[P(0, z: 4), P(20, z: 4)]]);
        var tie = new SignComponentShape(3, [[P(0, z: 4), P(20, z: 4)]]);
        var sign = Sign(P(8));
        Assert.Equal(20, a.Reference(sign)!.Value.Score);
        var grid = new SignComponentGrid([a, tie, b], TestContext.Current.CancellationToken);
        Assert.Equal(new SignComponentPair(sign.Id, 3), Assert.Single(grid.Match([sign], TestContext.Current.CancellationToken)));
        Assert.Empty(grid.Match([sign with { Direction = -Vector3.UnitX }], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PrefabReferencesUseTheInstancePassageGrade()
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2);
        var descriptor = new TruckLib.Models.Ppd.PrefabDescriptor
        {
            Nodes =
            [
                new() { Position = P(0), Direction = Vector3.UnitX, InputLines = [0, -1, -1, -1, -1, -1, -1, -1] },
                new() { Position = P(30), Direction = -Vector3.UnitX, OutputLines = [0, -1, -1, -1, -1, -1, -1, -1] }
            ],
            NavCurves =
            [
                new() { StartPosition = P(0), EndPosition = P(30), StartRotation = rotation, EndRotation = rotation, Length = 30 }
            ]
        };
        var prefab = new TruckLib.ScsMap.Prefab
        {
            Uid = 20,
            Nodes = [new TruckLib.ScsMap.Node { Uid = 21, Position = P(0) },
                new TruckLib.ScsMap.Node { Uid = 22, Position = P(30, 20) }]
        };
        Assert.True(PrefabPlacement.TryCreate(prefab, descriptor, out var placement));
        var ungraded = new SignOwnershipGeometry([new(PrefabPathGeometry.SampleCurve(descriptor.NavCurves[0], placement))]);
        var sign = Sign(P(15, 10));
        Assert.Null(ungraded.Reference(sign));
        var graded = SignOwnershipGeometry.Prefab(PrefabPathGeometry.BuildSignPaths(prefab, descriptor));
        var reference = Assert.IsType<SignReference>(graded.Reference(sign));
        Assert.Equal(0, reference.Curve);
        Assert.Equal(10, reference.Position.Y, 4);
    }

    [Fact]
    public void RouteUsesSharedIdentitiesAndShortestLaneStations()
    {
        const string id = "prefab:0000000000000001:0:1";
        var shortLane = Lane(0, 0, [P(0), P(15)]);
        var longLane = Lane(1, 1, [P(-5, z: 4), P(15, z: 4)]);
        var disconnected = Lane(2, 2, [P(0, z: 21), P(15, z: 21)]);
        var sign = new LimitSign("sign", P(7), Vector3.UnitX, false, new(SetKph: 50));
        var reference = new SignReference(true, 0, 0, 7 / 15d, sign.Position, Vector3.UnitX, 20);
        var edge = new RouteEdge(id, 10, 11, longLane.Points) { LanePaths = [longLane, shortLane] };

        var both = OwnedSignProjector.Build(edge, true, [(sign, reference)]);
        Assert.Equal(7, Assert.Single(both.On(null)).AlongMeters, 5);
        Assert.Equal(12, Assert.Single(both.On(longLane)).AlongMeters, 5);
        Assert.Same(shortLane.Points, both.RouteReference!.Points);
        var notShared = OwnedSignProjector.Build(edge with { LanePaths = [shortLane, disconnected] }, true, [(sign, reference)]);
        Assert.Empty(notShared.On(null));
        Assert.Single(notShared.On(shortLane));
        Assert.Empty(notShared.On(disconnected));
    }

    [Fact]
    public void CameraAndCityShareCrossComponentStationsAndApplySignsOnlyAfterTheTrigger()
    {
        var first = new RouteEdge("0000000000000001", 10, 11, [P(0), P(20)]);
        var second = new RouteEdge("0000000000000002", 11, 12, [P(20), P(50)]);
        var sign = new LimitSign("board", P(30, z: 3), Vector3.UnitX, false, new(SetKph: 30, Urban: true))
            { CityName = "Test" };
        var data = new SpeedLimitData(new Dictionary<ulong, RoadSpeedContext>
        {
            [1] = new(first, "local") { Country = "test", ReverseTraffic = false },
            [2] = new(second, "local") { Country = "test", ReverseTraffic = false }
        }, [sign], [], new Dictionary<string, TruckSpeedLimit> { ["test/local"] = new(80, 50, 90) }, null);
        var owned = new[] { (Owner: 2UL, Sign: sign, Reference: new SignReference(true, -1, 0, 1 / 3d, P(30), Vector3.UnitX, 20)) }
            .ToLookup(value => value.Owner, value => (value.Sign, value.Reference));
        var projected = ProjectedSignBuilder.BuildOwned(data, [], owned, new HashSet<ulong> { 1, 2 },
            TestContext.Current.CancellationToken);
        using var source = new RoadPathSource(new TruckLib.ScsMap.Map());
        var resolver = new SpeedLimitResolver(projected, source);
        var route = new[] { first, second };
        int? LimitAt(float cameraX) => resolver.ResolveOnPath(P(5), Vector3.UnitX, 70,
            new("camera", P(cameraX), Vector3.UnitX), route).Kph;
        Assert.Equal(70, LimitAt(29));
        Assert.Equal(70, LimitAt(30));
        Assert.Equal(30, LimitAt(31));

        var city = new CityEntryEventBuilder();
        var initial = Assert.Single(city.Build(route, 5, projected));
        Assert.Equal(30, initial.AlongMeters, 5);
        var progress = new RouteProgressTracker();
        _ = progress.Update("drive", route, RouteGeometry.ProjectStation(route, 1, P(30))!.Value);
        RouteEdge[] trimmed = [second];
        double trimmedStation = RouteGeometry.ProjectStation(trimmed, 0, P(30))!.Value;
        double canonicalStation = progress.Update("drive", trimmed, trimmedStation);
        double origin = canonicalStation - trimmedStation;
        Assert.Equal(initial.Id, Assert.Single(city.Build(trimmed, canonicalStation, projected, origin)).Id);
        Assert.Empty(city.Build(trimmed, canonicalStation + .01, projected, origin));
    }

    [Fact]
    public void ProjectionUsesThreeDimensionsEndpointsAndTheConfirmedRepeatedVisit()
    {
        var repeated = new RouteEdge("repeated", 1, 2, [P(0), P(30, 40)]);
        var loop = new RouteEdge("loop", 2, 1, [P(30, 40), P(0)]);
        RouteEdge[] path = [repeated, loop, repeated];
        var match = Assert.IsType<ValueTuple<int, double>>(
            new DirectedPathMatcher().MatchVisit(P(15, 20), Vector3.UnitX, path, firstVisitIndex: 2));
        Assert.Equal(2, match.Item1);
        Assert.Equal(125, RouteGeometry.ProjectStation(path, match.Item1, P(15, 20)));
        Assert.Equal(132, RouteGeometry.ProjectStation(path, match.Item1, P(0, 40)));
        Assert.Equal(100, RouteGeometry.ProjectStation(path, match.Item1, P(-5, -5)));
        Assert.Equal(150, RouteGeometry.ProjectStation(path, match.Item1, P(40, 50)));
        Assert.Null(RouteGeometry.ProjectStation([repeated, repeated], 1, P(0)));
        Assert.Null(RouteGeometry.ProjectStation([repeated], 2, P(0)));
    }

    [Fact]
    public void CameraFirstMatchesTheOriginalPassageWhenNeitherEndpointHasReferenceLaneMileage()
    {
        var road = new RouteEdge("0000000000000001", 10, 11, [P(0, z: 20), P(50, z: 20)]);
        var reference = road with { Points = [P(0), P(50)] };
        var actualLane = Lane(2, 2, [P(0, z: 20), P(50, z: 20)]);
        reference = reference with { ProjectionLanes = [(actualLane, null)] };
        var projection = new DirectedSignEvents([]);
        projection.UseRouteReference(reference);
        projection.Add(new("speed", 25, P(25), new(SetKph: 40)));
        var key = LimitEdgeKey.Of(road);
        var limits = new SpeedLimitData(new Dictionary<ulong, RoadSpeedContext>(), [], [],
            new Dictionary<string, TruckSpeedLimit> { ["test/local"] = new(80, 50, 90) }, null)
        {
            SignProjections = new(new Dictionary<LimitEdgeKey, DirectedSignEvents> { [key] = projection },
                new Dictionary<LimitEdgeKey, RoadSpeedContext?> { [key] = new(road, "local") { Country = "test" } }, true),
            RegionIndex = new([])
        };
        using var source = new RoadPathSource(new TruckLib.ScsMap.Map());
        var resolver = new SpeedLimitResolver(limits, source);
        var player = P(5, z: 20);
        var camera = new MonitoredCamera("camera", P(35, z: 20), Vector3.UnitX);

        Assert.Null(new DirectedPathMatcher().ProjectDistance(player, Vector3.UnitX, [reference]));
        Assert.Null(new DirectedPathMatcher().ProjectDistance(camera.MonitoringPosition, Vector3.UnitX, [reference]));
        Assert.Equal(40, resolver.ResolveOnPath(player, Vector3.UnitX, 70, camera, [road]).Kph);
        Assert.Null(resolver.ResolveOnPath(player, -Vector3.UnitX, 70, camera, [road]).Kph);
    }

    private static PrefabLanePath Lane(int slot, int curve, Vector3[] points)
        => new(1, 10, 11, slot, slot, 0, 0, 3, 3, [curve], points,
            Vector3.Distance(points[0], points[^1])) { CurveStartPointIndices = [0] };
}
