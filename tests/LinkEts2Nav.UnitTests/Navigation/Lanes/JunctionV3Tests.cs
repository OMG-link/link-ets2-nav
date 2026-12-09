using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Lanes")]
public sealed class JunctionV3Tests
{
    private static readonly Quaternion East = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2);
    private const string LegacyT = "hw_2-2_x_road_1_t_large.ppd";
    private const string LegacyTUk = "hw_2-2_x_road_1_t_large_uk.ppd";

    [Theory]
    [InlineData(3f, true)]
    [InlineData(2.999f, false)]
    public void UsesTheFirstSectionAndEnforcesThreeMeters(float spacing, bool valid)
    {
        var (prefab, descriptor) = Crossing(spacing);
        var planner = Planner(prefab, descriptor);
        if (!valid)
        {
            var error = Assert.Throws<JunctionOfflineContractException>(() => planner.Plan(prefab.Uid, 100));
            Assert.Equal("first-legal-cross-section", error.Contract);
            Assert.Contains("scripts/audit-junction-lanes.ps1", error.Message);
            return;
        }
        var layout = Assert.Single(planner.Plan(prefab.Uid, 100).Layouts).Value;
        Assert.Equal(0, layout.V3!.ReverseMeters);
        Assert.Equal(2, layout.Lanes.Count);
        Assert.Equal(3, layout.Lanes[1].Lateral - layout.Lanes[0].Lateral, 5);
        Assert.Equal("走左侧车道", layout.Instruction(101));
        Assert.Equal("走右侧车道", layout.Instruction(102));
    }

    [Theory]
    [InlineData(LegacyT)]
    [InlineData(LegacyTUk)]
    public void LegacyTCalculatesLaneSelectionAndRecordsAnUnavailableSection(string model)
    {
        var (prefab, descriptor) = Crossing(3);
        var plan = Planner(prefab, descriptor, model: model).Plan(prefab.Uid, 100);
        var layout = Assert.Single(plan.Layouts).Value;
        Assert.Equal("走右侧车道", layout.Instruction(102));
        Assert.Empty(plan.Diagnostics);

        (prefab, descriptor) = Crossing(2.999f);
        plan = Planner(prefab, descriptor, model: model).Plan(prefab.Uid, 100);
        Assert.Empty(plan.Layouts);
        Assert.Equal("first-legal-cross-section", Assert.Single(plan.Diagnostics).Contract);
    }

    [Fact]
    public void WideInterfaceRequiresNativeUpstreamButRoundaboutMembersAreExcluded()
    {
        var (prefab, descriptor) = Crossing(4);
        descriptor.NavCurves[1].StartRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 12 * MathF.PI / 180);
        var exception = Assert.Throws<JunctionOfflineContractException>(() => Planner(prefab, descriptor).Plan(prefab.Uid, 100));
        Assert.Equal("wide-interface-upstream", exception.Contract);
        Assert.Contains("spread", exception.Evidence);
        Assert.False(Planner(prefab, descriptor, rings: new HashSet<ulong> { prefab.Uid }).Plan(prefab.Uid, 100).Crosses);
        var legacyException = Assert.Throws<JunctionOfflineContractException>(
            () => Planner(prefab, descriptor, model: LegacyT).Plan(prefab.Uid, 100));
        Assert.Equal("wide-interface-upstream", legacyException.Contract);
    }

    [Fact]
    public void CombinesWideInterfaceWithItsNativeUpstreamLanes()
    {
        var (root, descriptor) = Crossing(4);
        descriptor.NavCurves[1].StartRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 12 * MathF.PI / 180);
        var (upstream, upstreamDescriptor) = Fixture(20, [
            (99ul,P(0,70),new[]{0,1},Array.Empty<int>()),
            (100ul,P(0,40),Array.Empty<int>(),new[]{0,1})
        ], [Curve(P(0, 70), P(0, 40)), Curve(P(4, 70), P(4, 40))], []);
        var planner = new JunctionV3Planner([new(root, descriptor), new(upstream, upstreamDescriptor)],
            node => node == 100 ? [root, upstream] : [], null, new HashSet<ulong>(), _ => "fixture.ppd", "fixture");
        var result = planner.Plan(root.Uid, 100);
        var section = Assert.Single(result.Layouts).Value.V3!;
        Assert.Equal(new[] { root.Uid, upstream.Uid }, section.Objects);
        Assert.Equal(new JunctionNativeInterface(upstream.Uid, 99), section.Entry);
        Assert.Contains(section.Lanes.SelectMany(lane => lane.Samples), sample => sample.Path.Any(curve => curve.Object == upstream.Uid));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyMergesInsideTheReverseScanViolateTheContract(bool scanThroughMerge)
    {
        var (prefab, desc) = Fixture(10, [
            (100ul,P(0,40),new[]{0,1,3},Array.Empty<int>()),
            (101ul,P(0,-40),Array.Empty<int>(),new[]{2}),
            (102ul,P(-4,-40),Array.Empty<int>(),new[]{4}),
            (103ul,P(-20,-20),new[]{5},Array.Empty<int>()),
            (104ul,P(20,-20),Array.Empty<int>(),new[]{5})
        ], [
            Curve(P(0,40),P(0,0),next:[2]),
            Curve(P(7,40),P(0,0),next:[2]),
            Curve(P(0,0),P(0,-40)),
            Curve(P(-8,40),P(scanThroughMerge?-1:-4,0),next:[4]),
            Curve(P(scanThroughMerge?-1:-4,0),P(scanThroughMerge?-1:-4,-40)),
            Curve(P(-20,-20),P(20,-20),East)
        ], [Hit(2, 20, 32), Hit(5, 20, 0)]);
        var planner = Planner(prefab, desc);
        if (scanThroughMerge)
        {
            var exception = Assert.Throws<JunctionOfflineContractException>(() => planner.Plan(prefab.Uid, 100));
            Assert.Equal("forward-merge-in-reverse-scan", exception.Contract);
            var legacy = Planner(prefab, desc, model: LegacyTUk).Plan(prefab.Uid, 100);
            Assert.Equal("forward-merge-in-reverse-scan", Assert.Single(legacy.Diagnostics).Contract);
            var layout = Assert.Single(legacy.Layouts).Value;
            Assert.True(layout.V3!.ReverseMeters > 0);
            Assert.NotNull(layout.Instruction(101));
        }
        else Assert.Equal(0, Assert.Single(planner.Plan(prefab.Uid, 100).Layouts).Value.V3!.ReverseMeters);
    }

    private static JunctionV3Planner Planner(Prefab prefab, PrefabDescriptor descriptor,
        IReadOnlySet<ulong>? rings = null, string model = "fixture.ppd")
        => new([new(prefab, descriptor)], _ => [prefab], null, rings ?? new HashSet<ulong>(), _ => model, "fixture");

    private static (Prefab, PrefabDescriptor) Crossing(float width)
        => Fixture(10, [
            (100ul,P(0,40),new[]{0,1},Array.Empty<int>()),
            (101ul,P(0,-40),Array.Empty<int>(),new[]{0}),
            (102ul,P(width,-40),Array.Empty<int>(),new[]{1}),
            (103ul,P(-20,0),new[]{2},Array.Empty<int>()),
            (104ul,P(20,0),Array.Empty<int>(),new[]{2})
        ], [
            Curve(P(0,40),P(0,-40)),
            Curve(P(width,40),P(width,-40)),
            Curve(P(-20,0),P(20,0),East)
        ], [Hit(0, 40, 32), Hit(2, 20, 0)]);

    private static (Prefab, PrefabDescriptor) Fixture(ulong uid, (ulong Uid, Vector3 Position, int[] In, int[] Out)[] nodes,
        List<NavCurve> curves, List<Intersection> conflicts)
    {
        var prefab = new Prefab { Uid = uid, Nodes = nodes.Select(node => (INode)new Node { Uid = node.Uid, Position = node.Position }).ToList() };
        var desc = new PrefabDescriptor
        {
            Nodes = nodes.Select(node => new ControlNode
            {
                Position = node.Position,
                Direction = -Vector3.UnitZ,
                InputLines = node.In,
                OutputLines = node.Out
            }).ToList(),
            NavCurves = curves,
            Intersections = conflicts
        };
        foreach (var (curve, id) in curves.Select((curve, id) => (curve, id)))
            foreach (int next in curve.NextLines) curves[next].PreviousLines.Add(id);
        return (prefab, desc);
    }

    private static Vector3 P(float x, float z) => new(x, 0, z);
    private static NavCurve Curve(Vector3 start, Vector3 end, Quaternion? direction = null, int[]? next = null)
    {
        var curve = new NavCurve
        {
            StartPosition = start,
            EndPosition = end,
            StartRotation = direction ?? Quaternion.Identity,
            EndRotation = direction ?? Quaternion.Identity,
            Length = Vector3.Distance(start, end)
        };
        foreach (int target in next ?? []) curve.NextLines.Add(target);
        return curve;
    }
    private static Intersection Hit(int curve, float at, uint flags) => new() { CurveId = (uint)curve, Position = at, Flags = new(flags) };
}
