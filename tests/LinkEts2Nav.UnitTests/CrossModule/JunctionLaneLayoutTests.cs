using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Probe;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public partial class JunctionLaneLayoutTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void PlacedCurvedApproachSpeaksBeforeEntryWithControlsMasked()
    {
        // ETS2 1.62.3.3, placed prefab 53C7716AA80E0001. The seven local native
        // curves below retain the input 9, the paths 10 to 16 to 8 and 11 to 17 to 4,
        // and its curved and straight approach geometry.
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
        descriptor.NavCurves[3].TrafficRule = "cross_line";
        descriptor.NavCurves[4].TrafficRule = "cross_line_s";
        descriptor.Semaphores.Add(new TruckLib.Models.Ppd.Semaphore { SemaphoreId = 5 });
        // Deliberately place test markings away from the native crossing entrances.
        descriptor.Signs.Add(new() { Model = "stop_line", Position = P(-2, -80) });
        descriptor.Signs.Add(new() { Model = "yield_line", Position = P(-9, -70) });
        var masked = JunctionLaneAudit.MaskRoadControls(descriptor);
        Intersection[] conflicts =
        [
            new() { CurveId = 3, Position = 1, Radius = 1 },
            new() { CurveId = 4, Position = 1, Radius = 1 }
        ];
        var analyzer = new JunctionLaneAnalyzer(prefab, descriptor, placement, conflicts, "ETS2 1.62.3.3");
        var layout = Assert.IsType<JunctionLaneLayout>(analyzer.ForApproach(0));
        var clean = new JunctionLaneAnalyzer(prefab, masked, placement, conflicts, "ETS2 1.62.3.3");
        Assert.True(JunctionLaneAudit.SameLayout(layout, clean.ForApproach(0)));
        Assert.All(masked.NavCurves, curve => Assert.Equal(-1, curve.SemaphoreId));
        Assert.Empty(masked.Semaphores);
        Assert.Empty(masked.Signs);
        Assert.Equal(2, descriptor.Signs.Count);
        Assert.Equal(2, layout.Lanes.Count);

        var passages = PrefabPathGeometry.Build(prefab, descriptor).Select(passage => passage with
            { Junction = new(2, 2, 1), JunctionLanes = layout }).ToArray();
        var through = passages.Single(passage => passage.EndNodeUid == 12);
        var approach = new RouteEdge("approach", 1, 11, [through.Points[0] - Vector3.UnitZ * 500, through.Points[0]]);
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
}
