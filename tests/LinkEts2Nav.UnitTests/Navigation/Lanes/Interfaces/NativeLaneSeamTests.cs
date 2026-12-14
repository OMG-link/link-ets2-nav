using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NativeLaneSeamTests
{
    [Trait("Group", "Lanes")]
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

    [Trait("Group", "Lanes")]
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

    [Trait("Group", "Lanes")]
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

        var ready = Index(Window([fixture.First, fixture.Second]), [fixture.First, fixture.Second]);
        Assert.Null(ready.Get(20).Issue);
        Assert.Equal(new NativeLanePair(1, 0, 2, 1), ready.Get(20).Value!.Pairs[0]);
        Assert.True(new LaneRoutePlanner().Build([Edge(before with { LaneSeams = ready }),
            Edge(after with { LaneSeams = ready })]).Complete);
        Assert.Same(issue, pending.Get(20).Issue);
    }

    [Trait("Group", "Lanes")]
    [Fact]
    public void RouteConfirmationUsesTheNativeSeamEvenWhenLocalReferencesDisagree()
    {
        var fixture=Straight();
        var sources=new[]{fixture.First,fixture.Second};
        var map=Window(sources);
        var seams=Index(map,sources);
        var shortLane=Path(1,10,20,0,0,0,0,new(0,0,-2),new(10,0,-2),seams);
        var compatible=Path(1,10,20,1,1,1,1,new(0,0,2),new(10,0,2),seams) with{LengthMeters=12};
        var next=Path(2,20,30,0,0,0,0,new(10,0,2),new(20,0,2),seams);
        var first=Edge(shortLane) with{LanePaths=[shortLane,compatible]};
        var second=Edge(next);
        var nearby=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=[first,second]};
        var route=RouteSnapshot.Parse([new(10,20,2),new(20,10,1),new(30,0,0)],DateTimeOffset.UnixEpoch);
        using var allowed=new RoadPathSource(nearby,confirmInOrder:true);
        var passage=Assert.Single(allowed.GetRouteComponents(route, 0));
        Assert.Equal(2,passage.Count);
        var reference=RouteReferenceStructure.Reference(nearby,passage[0]);
        Assert.Same(shortLane,reference.ReferenceLane);
        Assert.False(LaneRouteConnections.Between(shortLane,next,adjacent:true).Possible);
        Assert.True(LaneRouteConnections.Between(compatible,next,adjacent:true).Possible);
        using var disallowed=new RoadPathSource(nearby with{PrefabPaths=[Edge(shortLane),second]},confirmInOrder:true);
        Assert.Single(Assert.Single(disallowed.GetRouteComponents(route, 0)));
        Assert.Equal([0,1],disallowed.CheckedSdkPassages);
        Assert.Equal(MapQueryFailureKind.UnresolvedReference,Assert.IsType<MapQueryFailure>(Assert.Single(disallowed.MapIssues)).Kind);
    }

    [Trait("Group", "Lanes")]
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

    [Trait("Group", "Lanes")]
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

    [Trait("Group", "Lanes")]
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void DownstreamRoundaboutMattersOnlyIfTheSideAndAReferenceCanCrossTheSeam(int disconnectedCurve)
    {
        var fixture=Straight(30);
        var sources=new[]{fixture.First,fixture.Second};
        if(disconnectedCurve>=0)fixture.Second.Descriptor.NavCurves[disconnectedCurve].StartPosition+=new Vector3(0,2,0);
        var seams=Index(Window(sources),sources);
        var synthetic=ComponentContinuityTests.Soft(0);
        var downstream=synthetic[3] with
        {
            StartNodeUid=30,
            LanePaths=synthetic.Skip(3).SelectMany(edge=>edge.LanePaths).Select(path=>path with
                {EntryNodeUid=30,EntryLane=1-path.EntryLane,EntryOrder=1-path.EntryOrder,LaneSeams=seams}).ToArray()
        };
        var edges=synthetic.Take(2).Select(edge=>edge with
        {
            LanePaths=edge.LanePaths.Select(path=>path with{LaneSeams=seams}).ToArray()
        }).Append(downstream).ToArray();
        var issue=new MissingMapObjects([new(MapObjectKind.Item,42)],"The next roundabout joint has not loaded.");
        var graph=new NativeLaneGraph(edges,[],WaitingRoundabout(2,30,issue));
        var result=ComponentContinuityIndex.Build(graph,cancellationToken:TestContext.Current.CancellationToken).ForEntry(edges[1].Id)!;

        if(disconnectedCurve<0)
        {
            Assert.Equal(ComponentContinuityKind.NeedsMapObjects,result.Kind);
            Assert.Equal(issue.Keys,Assert.IsType<MissingMapObjects>(result.Issue).Keys);
        }
        else
        {
            Assert.Equal(ComponentContinuityKind.Natural,result.Kind);
            Assert.Null(result.Issue);
            Assert.Equal(0,Assert.Single(result.Lanes).TerminalDistanceFromExitMeters);
        }
    }

    [Trait("Group", "Lanes")]
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void UpstreamRoundaboutMattersOnlyIfBothLanesCanCrossTheSeam(int disconnectedCurve)
    {
        var fixture=Straight();
        var source=new[]{fixture.First,fixture.Second};
        if(disconnectedCurve>=0)fixture.Second.Descriptor.NavCurves[disconnectedCurve].StartPosition+=new Vector3(0,2,0);
        var seams=Index(Window(source),source);
        var ending=Path(2,20,30,1,0,1,0,new(10,0,-2),new(30,0,0),seams);
        var main=Path(2,20,30,0,0,0,0,new(10,0,2),new(30,0,0),seams);
        var left=Path(1,10,20,0,0,0,0,new(0,0,-2),new(10,0,-2),seams);
        var right=Path(1,11,20,0,1,0,1,new(0,0,2),new(10,0,2),seams);
        var fixtureGraph=SourceGeometryFixture.Graph([Edge(ending) with{LanePaths=[ending,main]},Edge(left),Edge(right)]);
        var issue=new MissingMapObjects([new(MapObjectKind.Item,42)],"The previous roundabout joint has not loaded.");
        var graph=new NativeLaneGraph(fixtureGraph.Edges,[],WaitingRoundabout(1,20,issue));
        var result=new LaneMergeOriginClassifier(graph).Classify(ending,10,main,10);

        if(disconnectedCurve<0)
        {
            Assert.Equal(LaneMergeKind.Uncertain,result.Kind);
            Assert.Equal(issue.Keys,Assert.IsType<MissingMapObjects>(result.MapIssue).Keys);
        }
        else
        {
            Assert.Equal(LaneMergeKind.LaneReduction,result.Kind);
            Assert.Null(result.MapIssue);
            Assert.Equal(10,result.BackwardMeters);
        }
    }

    private static LaneTraceStructures WaitingRoundabout(ulong prefab,ulong seam,MissingMapObjects issue)
        =>new(new HashSet<ulong>(),new HashSet<ulong>(),new Dictionary<ulong,RoundaboutStructure>(),
            new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>{{prefab,[new(seam,issue)]}});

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
    private static RouteEdge Edge(PrefabLanePath path) => new($"prefab:{path.PrefabUid:X16}:{path.EntryNodeUid}:{path.ExitNodeUid}",
        path.EntryNodeUid, path.ExitNodeUid, path.Points) { LanePaths = [path] };
}
