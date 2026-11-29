using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.UnitTests;

public sealed class NativeLaneSeamTests
{
    [Fact]
    public void MatchesAtTheThresholdAndKeepsUnmatchedAndEmptyDirections()
    {
        var first = new NativeLaneSide(1, [], [new(4, 0, Vector3.Zero), new(8, 1, new(0, 0, 6))]);
        var second = new NativeLaneSide(2,
            [new(7, 0, new(.55f, 0, 0)), new(5, 1, new(0, MathF.BitIncrement(.55f), 6)), new(1, 2, new(0, 0, 12))], []);
        var seam = NativeLaneSeamIndex.Match(20, first, second);
        Assert.Equal(new NativeLanePair(1, 4, 2, 7), Assert.Single(seam.Pairs));
        Assert.Empty(NativeLaneSeamIndex.Match(20, first with { Outputs = [] }, second).Pairs);
        Assert.Empty(NativeLaneSeamIndex.Match(20, first, second with { Inputs = second.Inputs.Skip(1).ToArray() }).Pairs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AmbiguousCandidateIncludesTheNativeReferences(bool reverseAmbiguity)
    {
        PrefabSeamPort near = new(0, 0, Vector3.Zero);
        PrefabSeamPort alsoNear = new(1, 1, new(.2f, 0, 0));
        var first = new NativeLaneSide(1, [], reverseAmbiguity ? [near, alsoNear] : [near]);
        var second = new NativeLaneSide(2, reverseAmbiguity ? [near] : [near, alsoNear], []);
        var exception = Assert.Throws<NavigationContractException>(() => NativeLaneSeamIndex.Match(20, first, second));
        Assert.Contains("0000000000000014", exception.Message);
        Assert.Contains("slot 1, curve 1", exception.Message);
    }

    [Fact]
    public void ANewMapWindowRetriesTheExactMissingItem()
    {
        var fixture = Straight();
        var incomplete = Window([fixture.First, fixture.Second], missing: 2);
        var pending = Index(incomplete, [fixture.First, fixture.Second]);
        var issue = Assert.IsType<MissingMapObjects>(pending.Get(20).Issue);
        Assert.Equal(new MapObjectKey(MapObjectKind.Item, 2), Assert.Single(issue.Keys));
        var before = Path(1, 10, 20, 0, 0, 0, 0, Vector3.Zero, new(10, 1, 0), pending);
        var after = Path(2, 20, 30, 1, 0, 1, 0, new(10, 1, 0), new(20, 2, 0), pending);
        Assert.Equal(issue.Keys, Assert.IsType<MissingMapObjects>(
            new LaneRoutePlanner().Build([Edge(before), Edge(after)]).MapIssue).Keys);
        Assert.Equal(issue.Keys, new RoadSlopeWindowSampler(new Dictionary<ulong, List<Road>>(), [Edge(before)])
            .Sample(10, false).MapIssue!.Keys);

        var ready = Index(Window([fixture.First, fixture.Second]), [fixture.First, fixture.Second]);
        Assert.Null(ready.Get(20).Issue);
        Assert.Equal(new NativeLanePair(1, 0, 2, 1), ready.Get(20).Value!.Pairs[0]);
        Assert.True(new LaneRoutePlanner().Build([Edge(before with { LaneSeams = ready }),
            Edge(after with { LaneSeams = ready })]).Complete);
        Assert.Same(issue, pending.Get(20).Issue);
    }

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

    [Fact]
    public void SourceTracingRemapsBothLanesAcrossTheDirectInterface()
    {
        var fixture = Straight();
        var source = new[] { fixture.First, fixture.Second };
        var seams = Index(Window(source), source);
        var ending = Path(2, 20, 30, 1, 0, 1, 0, new(10, 0, -2), new(30, 0, 0), seams);
        var main = Path(2, 20, 30, 0, 0, 0, 0, new(10, 0, 2), new(30, 0, 0), seams);
        var left = Path(1, 10, 20, 0, 0, 0, 0, new(0, 0, -2), new(10, 0, -2), seams);
        var right = Path(1, 11, 20, 0, 1, 0, 1, new(0, 0, 2), new(10, 0, 2), seams);
        var classifier = new LaneMergeOriginClassifier(SourceGeometryFixture.Graph([
            Edge(ending) with { LanePaths = [ending, main] }, Edge(left), Edge(right)]));
        var result = classifier.Classify(ending, 10, main, 10);
        Assert.Equal(LaneMergeKind.Ramp, result.Kind);
        Assert.Equal(10UL, result.EndingEntrance);
        Assert.Equal(11UL, result.MainEntrance);
    }

    [Fact]
    public void ForwardComponentAndAuxiliaryLaneGroupsUseTheSameReorderedSeam()
    {
        var fixture = Straight(30);
        var sources = new[] { fixture.First, fixture.Second };
        var seams = Index(Window(sources), sources);
        var synthetic = ComponentContinuityTests.Soft(0);
        var downstream = synthetic[3] with
        {
            StartNodeUid = 30,
            LanePaths = synthetic.Skip(3).SelectMany(edge => edge.LanePaths).Select(path => path with
                { EntryNodeUid = 30, EntryLane = 1 - path.EntryLane, EntryOrder = 1 - path.EntryOrder, LaneSeams = seams }).ToArray()
        };
        var edges = synthetic.Take(2).Select(edge => edge with
        {
            LanePaths = edge.LanePaths.Select(path => path with { LaneSeams = seams }).ToArray()
        }).Append(downstream).ToArray();
        var graph = new NativeLaneGraph(edges);
        var component = ComponentContinuityIndex.Build(graph,cancellationToken: TestContext.Current.CancellationToken).ForEntry(edges[1].Id)!;
        Assert.Equal(ComponentContinuityKind.Soft, component.Kind);
        Assert.Equal(downstream.Id, component.IntervalEnd!.EdgeId);
        var corridor = Assert.Single(AuxiliaryLaneIndex.Build(graph,TestContext.Current.CancellationToken).Corridors, c => c.Origin.Id == edges[1].Id);
        var terminal = Assert.Single(corridor.Terminals, t => t.Merges);
        Assert.Equal([0], terminal.SideOrders);
        Assert.Equal([1], terminal.MainOrders);

        foreach (var lane in fixture.Second.Descriptor.NavCurves) lane.StartPosition += new Vector3(0, 2, 0);
        var empty = Index(Window(sources), sources);
        var ended = new NativeLaneGraph(edges.Select(edge => edge with
        {
            LanePaths = edge.LanePaths.Select(path => path with { LaneSeams = empty }).ToArray()
        }).ToArray());
        var atSeam = ComponentContinuityIndex.Build(ended,cancellationToken: TestContext.Current.CancellationToken).ForEntry(edges[1].Id)!;
        Assert.Equal(ComponentContinuityKind.Natural, atSeam.Kind);
        Assert.Null(atSeam.Issue);
        Assert.Empty(AuxiliaryLaneIndex.Build(ended,TestContext.Current.CancellationToken).Corridors);
    }

    private static (PrefabPermissionSource First, PrefabPermissionSource Second) Straight(ulong joinUid = 20)
    {
        var join = new Node { Uid = joinUid, Position = new(10, 5, 0) };
        PrefabPermissionSource Side(ulong id, Node a, Node b, bool swap)
        {
            var prefab = new Prefab { Uid = id, Nodes = [a, b] };
            a.ForwardItem = prefab; b.BackwardItem = prefab;
            var descriptor = new PrefabDescriptor
            {
                Nodes = [new() { Position = Vector3.Zero, InputLines = swap ? [1, 0] : [0, 1], OutputLines = [] },
                    new() { Position = new(10, 0, 0), InputLines = [], OutputLines = [0, 1] }],
                NavCurves = [Curve(new(0, 0, -2), new(10, 0, -2)), Curve(new(0, 0, 2), new(10, 0, 2))]
            };
            return new(prefab, descriptor);
        }
        return (Side(1, new Node { Uid = 10 }, join, false), Side(2, join,
            new Node { Uid = joinUid == 30 ? 50UL : 30UL, Position = new(20, 8, 0) }, true));
    }

    private static NativeMap Window(PrefabPermissionSource[] sources, ulong missing = 0)
    {
        var map = new NativeMap();
        foreach (var source in sources)
        {
            if (source.Prefab.Uid == missing) continue;
            map.MapItems.Add(source.Prefab.Uid, source.Prefab);
            foreach (var node in source.Prefab.Nodes)
                if (!map.Nodes.ContainsKey(node.Uid)) map.Nodes.Add(node.Uid,node);
        }
        return map;
    }

    private static NativeLaneSeamIndex Index(NativeMap map, PrefabPermissionSource[] sources)
        => new(map, p => sources.Single(s => s.Prefab.Uid == p.Uid).Descriptor);
    private static Vector3 Point(float radius, int quarter) => (quarter % 4) switch
    {
        0 => new(radius, 0, 0), 1 => new(0, 0, -radius), 2 => new(-radius, 0, 0), _ => new(0, 0, radius)
    };
    private static Quaternion Heading(int quarter) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, quarter * MathF.PI / 2);
    private static NavCurve Curve(Vector3 start, Vector3 end)
        => new() { Length = Vector3.Distance(start, end), StartPosition = start, EndPosition = end,
            StartRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2),
            EndRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2) };
    private static PrefabLanePath Path(ulong uid, ulong from, ulong to, int input, int output, int inputOrder, int outputOrder,
        Vector3 start, Vector3 end, NativeLaneSeamIndex seams)
        => new(uid, from, to, input, output, inputOrder, outputOrder, 2, 2, [0], [start, end], Vector3.Distance(start, end)) { LaneSeams = seams };
    private static DirectedRoad Edge(PrefabLanePath path) => new($"prefab:{path.PrefabUid:X16}:{path.EntryNodeUid}:{path.ExitNodeUid}",
        path.EntryNodeUid, path.ExitNodeUid, path.Points) { LanePaths = [path] };
}
