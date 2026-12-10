using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class FerryNavigationTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void FerryIsAnActionWithShortFarPreviewsAndFullNearDirection()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var queued=new List<QueuedGuidanceSpeech>();coordinator.Queued+=queued.Add;
        var runtime=new NavigationRuntime(guidance:coordinator);
        foreach(float z in new[]{0f,700,1000,1100,1181})
        {
            var data=Data(scene.Route,z,Now);runtime.Process(data,scene.Map,Now);coordinator.Tick(data,Now);
        }
        Assert.Contains(queued,q=>q.Text=="五百米后，进入码头。");
        Assert.Contains(queued,q=>q.Text=="两百米后，进入码头。");
        const string full="进入Port A码头，乘坐前往Port B的轮渡";
        Assert.Contains(queued,q=>q.Text=="一百米后，"+full+"。");Assert.Contains(queued,q=>q.Text==full+"。");
        Assert.DoesNotContain(queued,q=>q.Text==NavigationPrompts.Continue());
        // Both known shores are planned, while only the current component publishes its event table.
        Assert.Equal(2,runtime.StructureBuildCount);Assert.Equal(1,runtime.EventPlanBuildCount);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void EnteringTheKnownFreeAreaEndsTheSeriesWithoutInventingAnInternalRoadDistance()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        var before=Data(scene.Route,1181,Now);runtime.Process(before,scene.Map,Now);coordinator.Tick(before,Now);
        var series=Assert.Single(coordinator.Timeline.Sources.Single(p=>p.Source=="navigation").Sequences);
        var entered=Data(scene.Route,1201,Now.AddSeconds(.2));var result=runtime.Process(entered,scene.Map,Now.AddSeconds(.2));coordinator.Tick(entered,Now.AddSeconds(.2));
        Assert.Contains("未唯一匹配",result.State);Assert.NotNull(runtime.ExpectedFerry);
        Assert.True(coordinator.Scheduler.IsConsumed("navigation",SpeechSequence.EndTriggerId(series.Id)));
        Assert.Contains(coordinator.Diagnostic.LatestTriggers,r=>r.Disposition==TriggerDisposition.Ended);
        // After booking, the SDK route snapshot starts at the arrival exit while placement is still in the departure port.
        var booked=RouteSnapshot.Parse([new(scene.Exit.Node.Uid,1000,100),new(scene.Exit.ForwardNode.Uid,0,0)],Now);
        runtime.Process(Data(booked,1250,Now.AddSeconds(.4),paused:true),scene.Map,Now.AddSeconds(.4));
        Assert.NotNull(runtime.ExpectedFerry);Assert.Equal("b",runtime.ExpectedFerry.Leg.Target.Id);
    }
}
