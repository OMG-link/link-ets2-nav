using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class WarningPlanningPipelineTests
{
    private sealed class Recording : IWarningPlanner,IWarningAnnouncer
    {
        public List<string> Events { get; } = [];
        public void Announce(CameraWarning warning)=>Events.Add("unexpected-playback");
        public IReadOnlyList<PlannedCameraWarning> Plans { get; private set; } = [];
        public void UpdatePlan(WarningSnapshot? snapshot, IReadOnlyList<PlannedCameraWarning> plans, DateTimeOffset now)
        { Events.Add("plan"); Plans = plans; }
        public void ClearPlan() { Events.Add("clear"); Plans = []; }
    }

    [Trait("Group", "TrafficRules")]
    [Fact]
    public void StandaloneCameraAnalysisPreparesButNeverCallsAnAudioCapablePlanner()
    {
        var now=DateTimeOffset.UtcNow;var map=new TruckLib.ScsMap.Map();
        var road=Road.Add(map,Vector3.Zero,new(1200,0,0),default);
        var route=RouteSnapshot.Parse([new(road.Node.Uid,1200,60),new(road.ForwardNode.Uid,0,0)],now);
        var camera=new CameraObservation("camera",new(1000,0,0),new(1000,0,0),Vector3.UnitX,true,"test","test");
        var recorder=new Recording();var pipeline=new NavigationRuntime(warnings:new(recorder));
        var data=new GameDataSnapshot(new(600,0,0,.75,20,600,true,false,1,now),route,RouteAvailability.Available,"s",true);
        var result=pipeline.ProcessFrame(data,new(map,[camera],[],[]),now);
        Assert.NotEmpty(recorder.Plans);Assert.Equal(new[]{"plan"},recorder.Events);
        Assert.NotNull(result.LastWarning);
    }


}
