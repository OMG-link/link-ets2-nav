using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "TrafficRules")]
public sealed class CameraComponentTests
{
    private static Vector3 P(float x, float y = 0, float z = 0) => new(x, y, z);

    private static CameraObservation Camera(Vector3 direction, float radius = 5)
        => new("1:0", P(0), P(0), direction, true, "/test.pmd", "speedcam.test")
        { TriggerDistanceMeters = radius, ActivePartVerified = true };

    private static LaneGeometrySample Lane(int slot, ulong from, ulong to, params Vector3[] points)
        => new(new RouteEdge("prefab:0000000000000001:0:1", from, to, points), slot, slot, points, true, []);

    [Fact]
    public void SelectsOnlyThreeDimensionalOrientedEntries()
    {
        var camera = Camera(Vector3.UnitX);
        var inclined = Lane(0, 1, 2, P(-8, 3), P(8, 3));
        var entry = Assert.IsType<CameraCrossing>(CameraCoverage.FirstEntry(camera, inclined));
        Assert.Equal(P(-4, 3), entry.Position);
        Assert.Equal(4, entry.Along, 6);
        Assert.Null(CameraCoverage.FirstEntry(camera, Lane(0, 1, 2, P(0), P(8))));
        Assert.Null(CameraCoverage.FirstEntry(camera, Lane(0, 1, 2, P(8), P(-8))));
        Assert.Null(CameraCoverage.FirstEntry(camera, Lane(0, 1, 2, P(-8, 5), P(8, 5))));
        Assert.Null(CameraCoverage.FirstEntry(Camera(Vector3.UnitZ), inclined));
        Assert.Null(CameraCoverage.FirstEntry(camera, Lane(0, 1, 2, P(-8, 6), P(8, 6))));
    }

    [Fact]
    public void AssignsAnExactSharedEntryToTheReceivingLane()
    {
        var camera = Camera(Vector3.UnitX);
        var incoming = Lane(0, 1, 2, P(-10), P(-5));
        var outgoing = Lane(0, 2, 3, P(-5), P(0));
        Assert.Null(CameraCoverage.FirstEntry(camera, incoming));
        Assert.Null(CameraCoverage.FirstEntry(camera, outgoing));
        var entry = Assert.IsType<CameraCrossing>(CameraCoverage.FirstEntry(camera, outgoing, _ => [incoming]));
        Assert.Equal(P(-5), entry.Position);
        Assert.Equal(0, entry.Along);
        var comingFromInside = Lane(0, 1, 2, P(0), P(-5));
        Assert.Null(CameraCoverage.FirstEntry(camera, outgoing, _ => [comingFromInside]));
        var internalEndpoint = Lane(0, 1, 3, P(-10), P(-5), P(0));
        Assert.Equal(5, CameraCoverage.FirstEntry(camera, internalEndpoint)!.Value.Along);
        var laterEntry = Lane(0, 1, 3, P(-10), P(10), P(-10), P(10));
        Assert.Equal(5, CameraCoverage.FirstEntry(camera, laterEntry)!.Value.Along);
    }

    [Fact]
    public void ReferenceLaneHitKeepsItsOwnActionPointEvenWithAnUncoveredLane()
    {
        var shortLane = Lane(0, 1, 2, P(-8), P(8));
        var longLane = Lane(1, 1, 2, P(-12, z: 2), P(12, z: 2));
        var outside = Lane(2, 1, 2, P(-12, z: 6), P(12, z: 6));
        var camera = Camera(Vector3.UnitX);
        var projection = CameraProjectionIndex.BuildPassage([longLane, shortLane, outside], [camera, camera]);
        var cameraEvent = Assert.Single(projection.Events);
        var crossing = CameraCoverage.FirstEntry(camera, shortLane)!.Value;
        Assert.Same(shortLane.Points, projection.Reference.Points);
        Assert.Equal(crossing, cameraEvent.Entry);
        Assert.Equal(CameraActionPoint.AtEntry(crossing), cameraEvent.ActionPoint);
        Assert.Equal(2, cameraEvent.ActionPoint.Along - RouteGeometry.ProjectOnEdge(projection.Reference, P(-7, z: 2))!.Value.Along, 6);
        Assert.Equal(1, cameraEvent.ActionPoint.Along - RouteGeometry.ProjectOnEdge(projection.Reference, P(-6))!.Value.Along, 6);
    }

    [Fact]
    public void UncoveredPrefabReferenceUsesTheShortestCoveredLaneEntryOnTheFixedReference()
    {
        var outside = Lane(0, 1, 2, P(-6, z: 6), P(6, z: 6));
        var longer = Lane(1, 1, 2, P(-9), P(9));
        var shortestHit = Lane(2, 1, 2, P(-8, z: 3), P(8, z: 3));
        var tiedHit = Lane(3, 1, 2, P(-8), P(8));
        var camera = Camera(Vector3.UnitX);
        var projection = CameraProjectionIndex.BuildPassage([longer, shortestHit, outside, tiedHit], [camera]);
        var cameraEvent = Assert.Single(projection.Events);
        Assert.Same(outside.Points, projection.Reference.Points);
        Assert.Equal(new Vector3(-4, 0, 3), cameraEvent.Entry.Position);
        Assert.Equal(new Vector3(-4, 0, 6), cameraEvent.ActionPoint.Position);
        Assert.Equal(2, cameraEvent.ActionPoint.Along, 6);
        Assert.Equal(1d / 6, cameraEvent.ActionPoint.Fraction, 6);

        var reverse = new[] { longer, shortestHit, outside, tiedHit }.Select(lane => lane with
        {
            Passage = lane.Passage with { StartNodeUid = 2, EndNodeUid = 1 },
            Points = lane.Points.Reverse().ToArray()
        }).ToArray();
        Assert.Empty(CameraProjectionIndex.BuildPassage(reverse, [camera]).Events);
    }

    [Fact]
    public void SpeedEstimateUsesTheCameraCrossingOnTheCorrespondingRoadReferenceSegment()
    {
        var center = new RouteEdge("0000000000000001", 10, 11, [P(0), P(20), P(40)]);
        var cameraLane = center with { Points = [P(0, z: 7), P(20, z: 7), P(40, z: 17)] };
        var key = LimitEdgeKey.Of(center);
        var signs = new DirectedSignEvents([]);
        signs.UseRouteReference(center);
        signs.Add(new ProjectedLimitSign("limit", 25, P(25), new(SetKph: 40)) { RoadSample = (1, .25) });
        var index = new ProjectedSignIndex(new Dictionary<LimitEdgeKey, DirectedSignEvents> { [key] = signs },
            new Dictionary<LimitEdgeKey, RoadSpeedContext?> { [key] = new(center, "local") { Country = "test" } }, true);
        var data = new RoadTrafficRuleData(new Dictionary<ulong, RoadSpeedContext>(), [], [],
            new Dictionary<string, TruckSpeedLimit> { ["test/local"] = new(80, 50, 90) }, null)
            { SignProjections = index, RegionIndex = new([]) };
        using var source = new RoadPathSource(new TruckLib.ScsMap.Map());
        var resolver = new SpeedLimitResolver(data, source);
        var now = DateTimeOffset.UnixEpoch;
        var game = new GameDataSnapshot(new(10, 0, 7, -.25, 10, 100, true, false, 1, now)
            { CurrentSpeedLimitKph = 70 }, RouteSnapshot.Parse([], now), RouteAvailability.None, "camera-test", true);
        var player = new RouteReferenceStructure([cameraLane]).Project(0, P(10, z: 7))!;

        CameraRouteEvent Target(double fraction)
        {
            var crossing = new CameraCrossing(Vector3.Lerp(cameraLane.Points[1], cameraLane.Points[2], (float)fraction),
                20 + Vector3.Distance(cameraLane.Points[1], cameraLane.Points[2]) * fraction, 1, fraction);
            var entry = crossing with { Position = P(5, z: 20), Segment = 0, Fraction = .25, Along = 5 };
            return new(0, cameraLane, Camera(Vector3.UnitX), entry, CameraActionPoint.AtEntry(crossing), crossing.Along);
        }
        Assert.Equal(20 + Math.Sqrt(500) * .25, SpeedLimitResolver.ReferenceStations(index, player, Target(.25))!.Value.Goal, 5);
        Assert.Equal(70, resolver.ResolveCameraEvent(game, player, Target(.24)).Kph);
        Assert.Equal(70, resolver.ResolveCameraEvent(game, player, Target(.25)).Kph);
        Assert.Equal(40, resolver.ResolveCameraEvent(game, player, Target(.26)).Kph);
    }

    [Fact]
    public void ReferenceVisitEndsStrictlyAfterEntryAndRepeatedVisitsKeepDistinctSpeechIdentity()
    {
        const string first = "1:0:visit:1:8.000";
        const string second = "1:0:visit:1:48.000";
        var engine = new CameraWarningEngine();
        var now = DateTimeOffset.UnixEpoch;
        WarningSnapshot At(string id, double distance) =>
            new("session", true, true, now,
                [new(id, distance < 0 ? CameraApproach.Behind : CameraApproach.RouteAhead, Math.Abs(distance), distance)
                    { ReferenceVisit = true }]);

        Assert.Single(engine.GetPlans(At(first, 1), now));
        Assert.Single(engine.GetPlans(At(first, 0), now));
        Assert.Empty(engine.PassedEncounters);
        Assert.Empty(engine.GetPlans(At(first, -.01), now));
        Assert.Equal(first, Assert.Single(engine.PassedEncounters).CameraId);
        Assert.Empty(engine.GetPlans(At(first, -.1), now));
        Assert.Empty(engine.PassedEncounters);
        Assert.Equal(second, Assert.Single(engine.GetPlans(At(second, 35), now)).CameraId);

        var tracker = new RouteProgressTracker();
        var approach = shortEdge("approach", 1, 2, 8);
        var road = shortEdge("camera", 2, 3, 20);
        Assert.Equal(11, tracker.Update("session", [approach, road], 11));
        Assert.Equal(11, tracker.Update("session", [road], 3));

        static RouteEdge shortEdge(string id, ulong from, ulong to, float length) => new(id, from, to, [P(0), P(length)]);
    }
}
