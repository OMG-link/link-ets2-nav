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
    public void ConfirmedArrivalEndsItsBoardingSeriesWithoutRequiringAnEntryPassage()
    {
        var scene=Scene();
        var store=new GameSnapshotStore();
        store.SetTransportStations(scene.Map.Ferries!);
        var coordinator=new GuidanceCoordinator();
        var runtime=new NavigationRuntime(guidance:coordinator);
        var host=new NavigationHostSession(coordinator,runtime,new(coordinator,new()),store);
        var before=Data(scene.Route,1181,Now);
        store.UpdateVehicle(before.Vehicle!);
        store.UpdateRoute(scene.Route);
        before=store.Capture(Now);
        host.Observe(before,Now,null);
        runtime.Process(before,scene.Map,Now);
        coordinator.Tick(before,Now);
        var series=Assert.Single(coordinator.Timeline.Sources.Single(p=>p.Source=="navigation").Sequences);
        var atPort=before.Vehicle! with{X=30,Z=1250,ReceivedAt=Now.AddSeconds(.2),SimulationTime=101};
        store.UpdateVehicle(atPort);
        Assert.False(coordinator.Scheduler.IsConsumed("navigation",SpeechSequence.EndTriggerId(series.Id)));

        var time=Now.AddSeconds(.4);
        store.UpdateVehicle(atPort with{X=10000,Z=0,ReceivedAt=time,SimulationTime=102});
        var arrived=store.Capture(time);
        Assert.NotNull(arrived.FerryArrival);
        Assert.True(host.Observe(arrived,time,null));
        Assert.True(coordinator.Scheduler.IsConsumed("navigation",SpeechSequence.EndTriggerId(series.Id)));
    }
}
