using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NativeLaneSeamTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneRouteSeam")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlopeSamplingFollowsThePairedSlotInBothDirectionsAndStopsAtAnEmptySeam(bool incoming)
    {
        var fixture = Straight();
        var source = new[] { fixture.First, fixture.Second };
        var ready = Index(Window(source), source);
        var first = Path(1, 10, 20, 0, 0, 0, 0, Vector3.Zero, new(10, 1, 0), ready);
        var next = Path(2, 20, 30, 1, 0, 1, 0, new(10, 1, 0), new(20, 2, 0), ready);
        RoadSlopeWindow Sample(PrefabLanePath a, PrefabLanePath b) =>
            new RoadSlopeWindowSampler(new Dictionary<ulong, List<Road>>(), [Edge(a), Edge(b)])
                .Sample(incoming ? 30UL : 10UL, incoming);
        var pending = Index(Window(source, missing: 2), source);
        var pendingSample = Sample(first with { LaneSeams = pending }, next with { LaneSeams = pending });
        Assert.Equal(new MapObjectKey(MapObjectKind.Item, 2), Assert.Single(pendingSample.MapIssue!.Keys));

        var sample = Sample(first, next);
        Assert.Equal(20, sample.CoveredMeters);
        Assert.Null(sample.MapIssue);
        Assert.Equal(Math.Atan(.1) * 180 / Math.PI, sample.AngleDegrees!.Value, 6);

        foreach (var curve in fixture.Second.Descriptor.NavCurves) curve.StartPosition += new Vector3(0, 2, 0);
        var empty = Index(Window(source), source);
        Assert.Empty(empty.Get(20).Value!.Pairs);
        var end = Sample(first with { LaneSeams = empty }, next with { LaneSeams = empty });
        Assert.Equal(10, end.CoveredMeters);
        Assert.Null(end.MapIssue);
        Assert.False(new LaneRoutePlanner().Build([Edge(first with { LaneSeams = empty }), Edge(next with { LaneSeams = empty })]).Complete);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Fact]
    public void TheSameRenumberedRingFeedsRoutePermissionsAndRoundaboutDirection()
    {
        var nodes = Enumerable.Range(0, 4).Select(i => new Node { Uid = (ulong)(100 + i), Position = Point(20, i) }).ToArray();
        var sources = Enumerable.Range(0, 4).Select(i =>
        {
            var n = nodes[i];
            var exit = nodes[(i + 1) % nodes.Length];
            var prefab = new Prefab { Uid = (ulong)(i + 1), Nodes = [n, exit] };
            n.ForwardItem = prefab; exit.BackwardItem = prefab;
            var descriptor = new PrefabDescriptor
            {
                Nodes = [new() { Position = n.Position, InputLines = [1, 0], OutputLines = [] },
                    new() { Position = exit.Position, InputLines = [], OutputLines = [0, 1] }],
                NavCurves = Enumerable.Range(0, 2).Select(lane =>
                {
                    float radius = lane == 0 ? 18 : 22;
                    var curve = Curve(Point(radius, i), Point(radius, i + 1));
                    curve.Length = radius * MathF.PI / 2;
                    curve.StartRotation = Heading(i); curve.EndRotation = Heading(i + 1);
                    if (i == 0 && lane == 1) curve.TrafficRule = "private";
                    return curve;
                }).ToList()
            };
            return new PrefabPermissionSource(prefab, descriptor);
        }).ToArray();
        var seams = Index(Window(sources), sources);
        var native = seams.Get(101).Value!;
        Assert.Contains(new NativeLanePair(1, 0, 2, 1), native.Pairs);
        var projected = PrefabPlayerAccessWindow.Build(sources, (_, _) => null, (_, _) => null,
            rule => rule == "private" ? false : null, token: TestContext.Current.CancellationToken, seams: seams);
        Assert.All(projected.Values, p => Assert.Equal(new[] { true, false }, p.AllowedCurves));

        var route = sources.Take(2).Select(source =>
        {
            int index = (int)source.Prefab.Uid - 1;
            return Edge(Path(source.Prefab.Uid, nodes[index].Uid, nodes[index + 1].Uid, 1, 0, 1, 0,
                Point(18, index), Point(18, index + 1), seams));
        }).ToArray();
        var planned = new LaneRoutePlanner().Build(route);
        Assert.True(planned.Complete);
        var transfer = Assert.Single(planned.Transfers);
        Assert.True(transfer.SameLaneVerified);
        Assert.False(transfer.AllowedLaneChange);

        var rings = new RoundaboutMapIndex();
        var sectors = nodes.Select(n => NativeMap.GetSectorOfCoordinate(n.Position)).ToArray();
        foreach (var source in sources.Where(source => source.Prefab.Uid != 2))
            rings.AddPrefab(source.Prefab, projected[source.Prefab.Uid]);
        rings.BuildNewSectors(sectors, TestContext.Current.CancellationToken, null, Index(Window(sources, missing: 2), sources));
        Assert.Empty(rings.Structures);
        Assert.Contains(rings.MapIssues.OfType<MissingMapObjects>(), issue => issue.Keys.Contains(new(MapObjectKind.Item, 2)));
        rings.AddPrefab(sources[1].Prefab, projected[2]);
        rings.BuildNewSectors(sectors,
            TestContext.Current.CancellationToken, null, seams);
        var ring = Assert.Single(rings.Structures);
        Assert.Equal(new ulong[] { 1, 2, 3, 4 }, ring.PrefabUids);
        Assert.All(ring.Ring, curve => Assert.Equal(0, curve.CurveIndex));
        Assert.True(ring.DirectionCheck?.NativeClosedReference);
    }
}
