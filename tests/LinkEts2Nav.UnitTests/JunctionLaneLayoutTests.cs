using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public class JunctionLaneLayoutTests
{
    [Theory]
    [InlineData(true, false, "Signal")]
    [InlineData(false, true, "MarkedStop")]
    [InlineData(false, false, "Conflict")]
    public void SingleEntranceExpandsIntoThreeLanesWithNonconsecutiveOutlets(bool signal, bool marked, string boundary)
    {
        var (prefab, descriptor) = Fixture([
            Curve(P(0, 40), P(0, 25), 1, 2, 3),
            Curve(P(0, 25), P(-4, 12), 4),
            Curve(P(0, 25), P(0, 10), 5),
            Curve(P(0, 25), P(4, 8), 6),
            Curve(P(-4, 12), P(-4, -12)), Curve(P(0, 10), P(0, -12)), Curve(P(4, 8), P(4, -12))
        ], [4, 6], [5]);
        Assert.True(PrefabPlacement.TryCreate(prefab, descriptor, out var placement));
        var analyzer = new JunctionLaneAnalyzer(prefab, descriptor, placement,
            [
                new() { CurveId = 4, Position = 10, Radius = 1 },
                new() { CurveId = 5, Position = 9, Radius = 1 },
                new() { CurveId = 6, Position = 8, Radius = 1 }
            ], signal ? new HashSet<int> { 4, 5, 6 } : new HashSet<int>(),
            marked ? [P(-4, 12), P(0, 10), P(4, 8)] : [], "map fixture");
        var layout = Assert.IsType<JunctionLaneLayout>(analyzer.ForApproach(0));
        Assert.Equal(boundary, layout.Boundary.ToString());
        Assert.Equal(new[] { -4f, 0f, 4f }, layout.Lanes.Select(lane => MathF.Round(lane.Position.X)));
        Assert.Equal("走左侧第一、第三车道", layout.Instruction(12));
        Assert.Equal("走左侧第二车道", layout.Instruction(13));
    }

    [Fact]
    public void StopBeforeTheForkKeepsBothMovementsOnOnePhysicalLane()
    {
        var (prefab, descriptor) = Fixture([
            Curve(P(0, 40), P(0, 25), 1, 2),
            Curve(P(0, 25), P(-6, 0)),
            Curve(P(0, 25), P(6, 0))
        ], [1], [2]);
        Assert.True(PrefabPlacement.TryCreate(prefab, descriptor, out var placement));
        var analyzer = new JunctionLaneAnalyzer(prefab, descriptor, placement, [], new HashSet<int> { 1, 2 }, [], "map fixture");
        var layout = Assert.IsType<JunctionLaneLayout>(analyzer.ForApproach(0));
        Assert.Equal(new ulong[] { 12, 13 }, Assert.Single(layout.Lanes).Exits.Order());
        Assert.Null(layout.Instruction(12));
        Assert.Null(layout.Instruction(13));
        var error = Assert.Throws<NavigationContractException>(() => layout.Instruction(14));
        Assert.Contains("map fixture, prefab 000000000000001F, approach 000000000000000B, exit 000000000000000E", error.Message);
    }

    [Fact]
    public void SemaphoreProfileUsesThePlacedOverrideAndRejectsBarriersAndModelOnlyLocators()
    {
        var prefab = new Prefab { SemaphoreProfile = "actual" };
        var profiles = new Dictionary<string, IReadOnlyList<string?>>
        {
            ["actual"] = ["barrier_automatic", "traffic_light"],
            ["locator"] = ["traffic_light"]
        };
        var signal = new TruckLib.Models.Ppd.Semaphore { Type = SemaphoreType.UseProfile, Profile = "locator", SemaphoreId = 1 };
        Assert.True(JunctionLanePlanning.IsTrafficLight(prefab, signal, profiles));
        signal.SemaphoreId = 0;
        Assert.False(JunctionLanePlanning.IsTrafficLight(prefab, signal, profiles));
        signal.Type = SemaphoreType.ModelOnly;
        Assert.False(JunctionLanePlanning.IsTrafficLight(prefab, signal, profiles));
    }

    [Fact]
    public void PlacedSignalSampleUsesBothStaggeredStopPositionsAndSpeaksBeforeEntry()
    {
        // ETS2 1.62.3.3, placed prefab 53C7716AA80E0001. The seven local native
        // curves below retain the input 9, the paths 10→16→8 and 11→17→4,
        // and the original positions and directions at both stop lines.
        var north = new Quaternion(0, 1, 0, 0);
        var northwest = new Quaternion(0, .880686f, 0, .47370058f);
        var west = new Quaternion(0, .70710677f, 0, .70710677f);
        var (prefab, descriptor) = Fixture([
            Native(P(-2.25f, -90), P(-2.25f, -85.71249f), 4.2875f, north, north, -1, 1, 2),
            Native(P(-2.25f, -85.71249f), P(-19.088898f, -54.300816f), 35.70f, north, northwest, -1, 3),
            Native(P(-2.25f, -85.71249f), P(-2.25f, -57.580723f), 28.13f, north, north, -1, 4),
            Native(P(-19.088898f, -54.300816f), P(-41.255722f, -47.24f), 23.29f, northwest, west, 5, 5),
            Native(P(-2.25f, -57.580723f), P(-2.25f, -2.539292f), 55.04f, north, north, 1, 6),
            Native(P(-41.255722f, -47.24f), P(-44.999825f, -47.24f), 3.74f, west, west, -1),
            Native(P(-2.25f, -2.539292f), P(-2.25f, 0), 2.54f, north, north, -1)
        ], [6], [5]);
        prefab.Uid = 0x53C7716AA80E0001;
        Assert.True(PrefabPlacement.TryCreate(prefab, descriptor, out var placement));
        var analyzer = new JunctionLaneAnalyzer(prefab, descriptor, placement, [], new HashSet<int> { 3, 4 }, [], "ETS2 1.62.3.3");
        var layout = Assert.IsType<JunctionLaneLayout>(analyzer.ForApproach(0));
        Assert.Equal(new[] { 4, 3 }, layout.Lanes.Select(lane => lane.Curve));
        Assert.InRange(Vector3.Distance(P(-2.25f, -57.580723f), layout.Lanes[0].Position), 0, .001f);
        Assert.InRange(Vector3.Distance(P(-19.088898f, -54.300816f), layout.Lanes[1].Position), 0, .001f);

        var passages = PrefabPathGeometry.Build(prefab, descriptor).Select(passage => passage with
            { Junction = new(2, 2, 1), JunctionLanes = layout }).ToArray();
        var through = passages.Single(passage => passage.EndNodeUid == 12);
        var approach = new DirectedRoad("approach", 1, 11, [through.Points[0] - Vector3.UnitZ * 500, through.Points[0]]);
        var action = Assert.Single(new NavigationManeuverDetector().FindSequence([approach, through], 0, [approach, .. passages]));
        Assert.Equal("直行，走左侧车道", action.JunctionLaneInstruction);
        var timeline = new GuidanceTimeline();
        var scheduler = new SpeechTriggerScheduler();
        var planner = new NavigationEventPlanner();
        var now = DateTimeOffset.UnixEpoch;
        timeline.Publish(planner.Build("session", "route", now, 300,
            [action with { DistanceMeters = 200, EntryDistanceMeters = 200, EndDistanceMeters = action.EndDistanceMeters - 300 }],
            true, false, false, scheduler));
        Assert.Contains(scheduler.Update(timeline, now, 0), report => report.Disposition == TriggerDisposition.Queued
            && report.Trigger.Text == "两百米后，直行，走左侧车道。");
    }

    [Fact]
    public void PlacedUnsignalizedSampleUsesTheStartOfTheNativeConflictRegion()
    {
        // ETS2 1.62.3.3, prefab 50BFD38B73A80001. Input curve 6 splits
        // into 7→9→10 and 8→11→12 before the first crossing on curve 11.
        var angled = new Quaternion(0, .18339749f, 0, .98303884f);
        var west = new Quaternion(0, .70710677f, 0, .70710677f);
        var south = Quaternion.Identity;
        var (prefab, descriptor) = Fixture([
            Native(P(2.25f, 0), P(2.25f, -2.8149703f), 2.81497f, south, south, -1, 1, 2),
            Native(P(2.25f, -2.8149703f), P(2.25f, -9.769714f), 6.95474f, south, south, -1, 3),
            Native(P(2.25f, -2.8149703f), P(1.1041851f, -9.488621f), 6.78f, south, angled, -1, 5),
            Native(P(2.25f, -9.769714f), P(2.25f, -34.499996f), 24.73f, south, south, -1, 4),
            Curve(P(2.25f, -34.499996f), P(2.25f, -35.999996f)),
            Native(P(1.1041851f, -9.488621f), P(-13.932398f, -20.25f), 18.55f, angled, west, -1, 6),
            Native(P(-13.932398f, -20.25f), P(-18.535126f, -20.25f), 4.60f, west, west, -1)
        ], [6], [4]);
        prefab.Uid = 0x50BFD38B73A80001;
        Assert.True(PrefabPlacement.TryCreate(prefab, descriptor, out var placement));
        var analyzer = new JunctionLaneAnalyzer(prefab, descriptor, placement,
            [new() { CurveId = 5, Position = 11.1f, Radius = 5.1f }], new HashSet<int>(), [], "ETS2 1.62.3.3");
        var layout = Assert.IsType<JunctionLaneLayout>(analyzer.ForApproach(0));
        Assert.Equal(JunctionLaneBoundary.Conflict, layout.Boundary);
        Assert.Equal(new[] { 5, 3 }, layout.Lanes.Select(lane => lane.Curve));
        Assert.InRange(layout.Lanes[0].Position.Z, -14.75f, -14.65f);
        Assert.Equal("走左侧车道", layout.Instruction(12));
        Assert.Equal("走右侧车道", layout.Instruction(13));
    }

    [Fact]
    public void ReadingASelectedJunctionPassageRequestsItsMissingMapObjects()
    {
        var key = new MapObjectKey(MapObjectKind.Item, 71);
        var dependency = new MissingMapObjects([key], "Need a junction boundary road.");
        var passage = new DirectedRoad("prefab:1:0:1", 11, 12, [P(0, 0), P(0, -25)])
        {
            Junction = new(2, 2, 1), JunctionLaneDependency = dependency
        };
        var issues = new List<MapQueryIssue>();
        using var source = new RoadPathSource(new(), [passage], reportMapIssue: issues.Add);
        Assert.Empty(issues);
        var route = RouteSnapshot.Parse([new(11, 25, 5), new(12, 0, 0)], DateTimeOffset.UnixEpoch);
        var component = Assert.Single(source.GetRouteComponents(route));
        Assert.Equal([key], Assert.IsType<MissingMapObjects>(Assert.Single(issues)).Keys);
        Assert.Empty(new NavigationManeuverDetector().FindSequence(component, 0, source.GetNavigationGraph(), out var confirmed));
        Assert.Equal(0, confirmed);
    }

    private static (Prefab, PrefabDescriptor) Fixture(List<NavCurve> curves, int[] left, int[] right)
    {
        var controls = new List<ControlNode>
        {
            new() { Position = P(0, 40), Direction = -Vector3.UnitZ, InputLines = [0], OutputLines = [] },
            new() { Position = P(-5, 0), Direction = Vector3.UnitZ, InputLines = [], OutputLines = left },
            new() { Position = P(5, 0), Direction = Vector3.UnitZ, InputLines = [], OutputLines = right }
        };
        for (int index = 0; index < curves.Count; index++)
            foreach (int next in curves[index].NextLines) curves[next].PreviousLines.Add(index);
        return (new() { Uid = 31, Nodes = controls.Select((node, index) =>
            (INode)new Node { Uid = (ulong)(index + 11), Position = node.Position }).ToList() },
            new() { Nodes = controls, NavCurves = curves });
    }

    private static Vector3 P(float x, float z) => new(x, 0, z);

    private static NavCurve Curve(Vector3 start, Vector3 end, params int[] next)
        => Native(start, end, Vector3.Distance(start, end), Quaternion.Identity, Quaternion.Identity, -1, next);

    private static NavCurve Native(Vector3 start, Vector3 end, float length, Quaternion startsFacing,
        Quaternion endsFacing, short semaphore, params int[] next)
    {
        var curve = new NavCurve
        {
            StartPosition = start, EndPosition = end, Length = length,
            StartRotation = startsFacing, EndRotation = endsFacing, SemaphoreId = semaphore
        };
        foreach (int index in next) curve.NextLines.Add(index);
        return curve;
    }
}
