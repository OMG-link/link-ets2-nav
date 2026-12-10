using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class WarningPlanningPipelineTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteTrafficRules")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void RealRoadPipelinePlansBeforeThresholdsAndEmitsBothStages()
    {
        var now = new DateTimeOffset(2026, 11, 7, 0, 0, 0, TimeSpan.Zero);
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, Vector3.Zero, new(1200, 0, 0), default);
        var route = RouteSnapshot.Parse([new(road.Node.Uid, 1200, 60), new(road.ForwardNode.Uid, 0, 0)], now);
        var camera = new CameraObservation("camera", new(1000, 0, 0), new(1000, 0, 0),
            Vector3.UnitX, true, "/model/test.pmd", "speedcam.20");
        var nearby = new NearbyMapSnapshot(map, [camera], [], []);
        var guidance=new GuidanceCoordinator();var queued=new List<QueuedGuidanceSpeech>();guidance.Queued+=cue=>{if(cue.Source=="landmarks")queued.Add(cue);};
        var pipeline = new NavigationRuntime(guidance:guidance);
        GameDataSnapshot Data(double x) => new(new(x, 0, 0, .75, 20, 1200-x, true, false, 1, now),
            route, RouteAvailability.Available, "session", true);
        void Step(GameDataSnapshot data){guidance.Observe(data,now);pipeline.ProcessFrame(data,nearby,now);guidance.Tick(data,now);}
        Step(Data(100));
        Assert.Equal(new double[]{-500,-200},guidance.Timeline.Sources.Single(source=>source.Source=="landmarks").Triggers.Select(t=>t.SequenceOrder));
        Assert.Empty(queued);
        Step(Data(501));Step(Data(801));
        Assert.Equal(new double[]{-500,-200},queued.Where(q=>q.Source=="landmarks").Select(q=>q.SequenceOrder));
        Assert.All(guidance.Diagnostic.LatestTriggers,r=>Assert.NotNull(r.Sequence.End));
        Step(Data(810) with{IsVehicleUsable=false});
        Assert.False(guidance.Timeline.Sources.Single(source=>source.Source=="landmarks").Active);
        pipeline.Reset();Assert.False(guidance.Timeline.Sources.Single(source=>source.Source=="landmarks").Active);
    }
}
