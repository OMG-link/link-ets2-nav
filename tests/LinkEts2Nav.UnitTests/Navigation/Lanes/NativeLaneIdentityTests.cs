using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Lanes")]
public sealed class NativeLaneIdentityTests
{
    [Fact]
    public void MainContinuationSurvivesWhenRepresentativePathUsesShorterSideBranch()
    {
        var prefab = new Prefab
        {
            Uid = 42,
            Nodes = [new Node { Uid = 10, Position = Vector3.Zero },
                new Node { Uid = 20, Position = new(0, 0, -40) }]
        };
        var sideRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new ControlNode { InputLines = [-1, 0], OutputLines = [] },
                new ControlNode { Position = new(0, 0, -40), InputLines = [], OutputLines = [-1, -1, 3] }],
            NavCurves =
            [
                new NavCurve { StartPosition = Vector3.Zero, EndPosition = new(0, 0, -10), Length = 10,
                    StartRotation = Quaternion.Identity, EndRotation = Quaternion.Identity, NextLines = { 1, 2 } },
                new NavCurve { StartPosition = new(0, 0, -10), EndPosition = new(0, 0, -30), Length = 20,
                    StartRotation = Quaternion.Identity, EndRotation = Quaternion.Identity, PreviousLines = { 0 }, NextLines = { 3 } },
                new NavCurve { StartPosition = new(0, 0, -10), EndPosition = new(0, 0, -30), Length = 10,
                    StartRotation = sideRotation, EndRotation = sideRotation, PreviousLines = { 0 }, NextLines = { 3 } },
                new NavCurve { StartPosition = new(0, 0, -30), EndPosition = new(0, 0, -40), Length = 10,
                    StartRotation = Quaternion.Identity, EndRotation = Quaternion.Identity, PreviousLines = { 1, 2 } }
            ]
        };
        var geometry = PrefabPathGeometry.BuildNavigation(prefab, descriptor, []);
        var representative = Assert.Single(Assert.Single(geometry.Paths).LanePaths);
        Assert.Equal([0, 2, 3], representative.CurveIndices);

        var graph = new NativeLaneGraph([], [geometry.Geometry!]);
        var tracer = new NativeLaneIdentityTracer(graph.PrefabGeometry(prefab.Uid)!);
        var forward = tracer.FromInput(10, 1);
        var backward = tracer.FromOutput(20, 2);

        Assert.Empty(graph.Edges);
        Assert.Equal(NativeLaneTraceEnd.Port, forward.End);
        Assert.Equal(new NativeLanePort(20, 2, 0, 3), forward.Port);
        Assert.Equal([0, 1, 3], forward.CurveIndices);
        Assert.Equal(NativeLaneTraceEnd.Port, backward.End);
        Assert.Equal(new NativeLanePort(10, 1, 0, 0), backward.Port);
        Assert.Equal([3, 1, 0], backward.CurveIndices);

        // A second entrance supplies merge-priority context to the component index.
        var original=Assert.Single(geometry.Paths) with{JoinPriority=new(10,[],[],9,"confirmed original entrance")};
        var extraCurve=Curve(4,new(4,0,0),new(4,0,-40),[],[]);
        var native=geometry.Geometry! with
        {
            Curves=[..geometry.Geometry!.Curves,extraCurve],
            Inputs=[..geometry.Geometry.Inputs,new(30,0,0,4)],
            Outputs=[..geometry.Geometry.Outputs,new(20,3,1,4)]
        };
        var otherPath=new PrefabLanePath(42,30,20,0,3,0,1,1,2,[4],[extraCurve.Start,extraCurve.End],40)
            {NativeGeometry=native,CurveStartPointIndices=[0]};
        var other=new RouteEdge("prefab:000000000000002A:2:1",30,20,otherPath.Points)
            {LanePaths=[otherPath],JoinPriority=original.JoinPriority};
        var graphWithArms=new NativeLaneGraph([original,other],[native]);
        var result=Assert.Single(ComponentContinuityIndex.Build(graphWithArms).ForEntry(original.Id)!.Lanes);
        Assert.Equal(1,result.NativeEntrySlot);
        Assert.Equal(2,result.NativeExitSlot);
        Assert.Equal([0,1,3],result.CurveIndices);
        Assert.Equal(ComponentLaneFate.Continues,result.Fate);

        var reversed=Assert.Single(graphWithArms.TracePaths.For(original,upstream:true));
        Assert.Equal((1,2),(reversed.EntryLane,reversed.ExitLane));
        Assert.Equal([0,1,3],reversed.CurveIndices);
        var differentRepresentative=original with{LanePaths=[reversed]};
        var repeated=Assert.Single(ComponentContinuityIndex.Build(new([differentRepresentative,other],[native]))
            .ForEntry(original.Id)!.Lanes);
        Assert.Equal(result with{CurveIndices=[]},repeated with{CurveIndices=[]});
        Assert.Equal(result.CurveIndices,repeated.CurveIndices);
    }

    [Fact]
    public void DeathIsRecordedBeforeSharedCurveSplitsTowardTwoPorts()
    {
        var origin = new Vector3(0, 0, -10);
        var split = new Vector3(0, 0, -20);
        var geometry = WithPorts(
            [Curve(0, Vector3.Zero, origin, [], [2]),
                Curve(1, new(10, 0, 0), origin, [], [2]) with { Blinker = LaneBlinker.Left },
                Curve(2, origin, split, [0, 1], [3, 4]),
                Curve(3, split, new(0, 0, -30), [2], []),
                Curve(4, split, new(10, 0, -30), [2], [])],
            [new(10, 0, 0, 0), new(11, 0, 0, 1)],
            [new(20, 0, 0, 3), new(21, 0, 0, 4)]);
        var tracer = new NativeLaneIdentityTracer(geometry);

        var incoming = tracer.FromInput(11, 0);
        var outgoing = tracer.FromOutput(21, 0);

        Assert.Equal(NativeLaneTraceEnd.MergeDeath, incoming.End);
        Assert.Equal([1], incoming.CurveIndices);
        Assert.Equal(2, incoming.Point?.SharedCurveIndex);
        Assert.Equal(NativeLaneTraceEnd.SplitBirth, outgoing.End);
        Assert.Equal([4], outgoing.CurveIndices);
        Assert.Equal(2, outgoing.Point?.SharedCurveIndex);
    }

    [Fact]
    public void OfficialTollLaneKeepsItsNativeEventsAndPhysicalOutlet()
    {
        string? game=Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_GAME");
        Assert.SkipWhen(string.IsNullOrEmpty(game),"Set LINK_ETS2_ROUTE_TEST_GAME to inspect the official map.");
        const ulong owner=0x327CD7E01AC60001, from=0x327CD80CC0460000, to=0x37B8C6A464CB0000;
        using var mount=new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(game!));
        using var data=GameDataManager.FromMountedArchives(mount,gamePath:game);
        data.Prepare(TestContext.Current.CancellationToken);
        var center=TruckLib.ScsMap.Map.GetSectorOfCoordinate(new(-51738,0,42417));
        var sectors=from x in Enumerable.Range(center.X-1,3) from z in Enumerable.Range(center.Z-1,3) select new SectorCoordinate(x,z);
        var window=data.ReadWindow(sectors);
        var prefab=Assert.IsType<Prefab>(window.MapItems[owner]);
        var resource=data.World.Prefabs[prefab.Model.ToString()].Descriptor;
        var descriptor=data.GetPrefabDescription(resource);
        var player=PrefabPlayerAccess.Build(prefab,descriptor,data.TrafficDefinitions,data.Map);
        var navigation=data.GetPrefabNavigation(prefab,resource,descriptor,player.Descriptor,player.CacheKey);
        var native=navigation.Geometry!;
        var tracer=new NativeLaneIdentityTracer(native);
        var input=tracer.FromInput(from,1);
        Assert.Equal(NativeLaneTraceEnd.MergeDeath,input.End);
        Assert.Contains(53,input.CurveIndices);
        Assert.Equal(64,input.Point?.SharedCurveIndex);
        var output=tracer.FromOutput(to,1);
        Assert.Equal(NativeLaneTraceEnd.SplitBirth,output.End);
        var graph=new NativeLaneGraph(navigation.Passages.Values.ToArray(),[native]);
        var edge=Assert.Single(graph.Edges,edge=>edge.StartNodeUid==from&&edge.EndNodeUid==to);
        var physical=Assert.Single(graph.TracePaths.For(edge),path=>path.EntryLane==1&&path.ExitLane==1);
        Assert.Contains(53,physical.CurveIndices);
        Assert.Equal(Assert.Single(native.Outputs,port=>port.NodeUid==to&&port.Slot==1).CurveIndex,physical.CurveIndices[^1]);
    }

    [Fact]
    public void EqualBranchesHaveNoMainContinuation()
    {
        var split = new Vector3(0, 0, -10);
        var tracer = new NativeLaneIdentityTracer(WithPorts(
            [Curve(0, Vector3.Zero, split, [], [1, 2]),
                Curve(1, split, new(-10, 0, -20), [0], []),
                Curve(2, split, new(10, 0, -20), [0], [])],
            [new(10, 0, 0, 0)],
            [new(20, 0, 0, 1), new(21, 0, 0, 2)]));

        var trace = tracer.FromInput(10, 0);

        Assert.Equal(NativeLaneTraceEnd.NoMainContinuation, trace.End);
        Assert.Equal(0, trace.Point?.SharedCurveIndex);
        Assert.Equal([0], trace.CurveIndices);
        Assert.Null(trace.Port);
    }

    [Fact]
    public void UpstreamOriginStopsAtTheNativeMergeWithNoMainContinuation()
    {
        var shared = new Vector3(0, 0, -10);
        var geometry = WithPorts(
            [Curve(0, new(-10, 0, 0), shared, [], [2]),
                Curve(1, new(10, 0, 0), shared, [], [2]),
                Curve(2, shared, new(0, 0, -20), [0, 1], []),
                Curve(3, new(4, 0, 0), new(4, 0, -20), [], [])],
            [new(10, 0, 0, 0), new(10, 1, 1, 1), new(10, 2, 2, 3)],
            [new(20, 0, 0, 2), new(20, 1, 1, 3)]);
        var upstream = new PrefabLanePath(geometry.PrefabUid, 10, 20, 0, 0, 0, 0, 3, 2, [0, 2],
            [geometry.Curves[0].Start, shared, geometry.Curves[2].End], 24);
        var ending = new PrefabLanePath(43, 30, 40, 0, 0, 0, 0, 2, 1, [0],
            [new(0, 0, -30), new(0, 0, -50)], 20);
        var main = ending with { EntryLane = 1, EntryOrder = 1 };
        var graph = new NativeLaneGraph(
            [new("prefab:42:0:1", 10, 20, upstream.Points) { LanePaths = [upstream] },
                new("road", 20, 30, [new(0, 0, -20), new(0, 0, -30)]),
                new("prefab:43:0:1", 30, 40, ending.Points) { LanePaths = [ending, main] }],
            [geometry]);

        var result = new LaneMergeOriginClassifier(graph).Classify(ending, 5, main, 5);

        Assert.Equal(LaneMergeKind.LaneReduction, result.Kind);
        Assert.Null(result.MapIssue);
        Assert.Equal(new LaneMergeSourceBoundary(geometry.PrefabUid, 20, 0, 2, 25), result.NativeBoundary);
    }

    [Fact]
    public void InternalEndIsNotAnOutlet()
    {
        var prefab = new Prefab { Uid = 42, Nodes = [new Node { Uid = 10, Rotation = Quaternion.Identity }] };
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new ControlNode { Direction = -Vector3.UnitZ, InputLines = [0], OutputLines = [] }],
            NavCurves = [new NavCurve { StartPosition = Vector3.Zero, EndPosition = new(0, 0, -10), Length = 10,
                StartRotation = Quaternion.Identity, EndRotation = Quaternion.Identity }]
        };
        var navigation = PrefabPathGeometry.BuildNavigation(prefab, descriptor, []);

        Assert.Empty(navigation.Paths);
        var graph = new NativeLaneGraph(navigation.Paths, [navigation.Geometry!]);
        var trace = new NativeLaneIdentityTracer(graph.PrefabGeometry(prefab.Uid)!).FromInput(10, 0);
        Assert.Equal(NativeLaneTraceEnd.InternalEnd, trace.End);
        Assert.Equal([0], trace.CurveIndices);
        Assert.Null(trace.Port);
    }

    [Fact]
    public void ClosedContinuationKeepsItsCycleSeparateFromAnInternalEnd()
    {
        var turn = new Vector3(0, 0, -10);
        var tracer = new NativeLaneIdentityTracer(WithPorts(
            [Curve(0, Vector3.Zero, turn, [1], [1]),
                Curve(1, turn, Vector3.Zero, [0], [0])],
            [new(10, 0, 0, 0)], []));

        var trace = tracer.FromInput(10, 0);

        Assert.Equal(NativeLaneTraceEnd.Cycle, trace.End);
        Assert.Equal([0, 1], trace.CurveIndices);
        Assert.Null(trace.Port);
    }

    private static NativeLaneCurve Curve(int index, Vector3 start, Vector3 end, int[] previous, int[] next)
        => new(index, start, end, end - start, end - start, next, previous);

    private static NativeLaneGeometry WithPorts(NativeLaneCurve[] curves, NativeLanePort[] inputs, NativeLanePort[] outputs)
        => new(42, curves)
        {
            Inputs = inputs,
            Outputs = outputs,
            InputCurveIndices = inputs.Select(port => port.CurveIndex).ToArray(),
            OutputCurveIndices = outputs.Select(port => port.CurveIndex).ToArray()
        };
}
