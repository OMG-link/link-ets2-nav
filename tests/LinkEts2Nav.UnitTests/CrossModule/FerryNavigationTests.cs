using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class FerryNavigationTests
{
    [Trait("Group","CrossModule")]
    [Trait("Interface","ManeuverPlayback")]
    [Theory]
    [InlineData(0)]
    [InlineData(340)]
    public void BoardingUsesTheSdkEntranceAndExitWithoutTransportTelemetry(int afterExit)
    {
        var scene=Scene();
        var store=new GameSnapshotStore();
        var played=new List<QueuedGuidanceSpeech>();
        var coordinator=new GuidanceCoordinator();
        coordinator.Queued+=played.Add;
        using var runtime=new NavigationRuntime(guidance:coordinator);
        var host=new NavigationHostSession(coordinator,runtime,new(coordinator,new()),store);
        var outgoing=scene.Route.Nodes[4].Uid;

        Frame(0,1181,0,scene.Route.Nodes);
        var plan=Assert.Single(coordinator.Timeline.Sources,item=>item.Source=="navigation");
        var boarding=Assert.Single(plan.Sequences);
        Assert.Equal(new SdkPassageSpeechEnd(4,outgoing),boarding.End);
        Assert.Empty(played);
        Assert.Equal(1200,Assert.Single(boarding.Triggers).AlongMeters,4);

        var entrance=Frame(0,1200,1,scene.Route.Nodes);
        string boardingTrigger=Assert.Single(played,item=>item.EventId.StartsWith("ferry:",StringComparison.Ordinal)).TriggerId;
        Assert.Equal("\u8fdb\u5165\u7801\u5934\u3002",coordinator.LastQueued("navigation"));
        Assert.False(coordinator.Scheduler.IsConsumed("navigation",SpeechSequence.EndTriggerId(boarding.Id)));

        var exit=Frame(10000,100+afterExit,2,scene.Route.Nodes.Skip(4));
        Assert.Null(exit.FerryArrival);
        Assert.Null(exit.FerryUse);
        Assert.Equal(entrance.SessionId,exit.SessionId);
        Assert.Equal(entrance.NavigationRoute.ContinuityGeneration,exit.NavigationRoute.ContinuityGeneration);
        var resumed=Assert.Single(coordinator.Timeline.Sources,item=>item.Source=="navigation");
        Assert.Equal(plan.CoordinateFrame,resumed.CoordinateFrame);
        Assert.Equal(1200+afterExit,resumed.PlayerAlongMeters,4);
        Assert.True(Assert.Single(resumed.Sequences,sequence=>sequence.Id==boarding.Id).Ended);
        Assert.True(coordinator.Scheduler.IsConsumed("navigation",SpeechSequence.EndTriggerId(boarding.Id)));
        Assert.Equal(TriggerDisposition.Queued,coordinator.Scheduler.Disposition("navigation",boardingTrigger));

        Frame(10000,980,3,scene.Route.Nodes.Skip(4));
        Assert.Single(played,item=>item.EventId.StartsWith("ferry:",StringComparison.Ordinal));
        Assert.Contains(played,item=>item.Text=="\u5230\u8fbe\u76ee\u7684\u5730\u9644\u8fd1\uff0c\u5bfc\u822a\u7ed3\u675f\u3002");
        return;

        GameDataSnapshot Frame(double x,double z,int second,IEnumerable<RouteNode> nodes)
        {
            var now=Now.AddSeconds(second);
            var vehicle=new VehicleSnapshot(x,0,z,.5,10,1000,true,false,(ulong)second+1,now);
            store.UpdateVehicle(vehicle);
            store.UpdateRoute(RouteSnapshot.Parse(nodes,now));
            var data=store.Capture(now);
            host.Observe(data,now,null);
            runtime.ProcessFrame(data,scene.Map,now);
            coordinator.Tick(data,now);
            return data;
        }
    }

    [Trait("Group","CrossModule")]
    [Trait("Interface","ManeuverPlayback")]
    [Fact]
    public void VerifiedStationArrivalDoesNotEndBoardingBeforeTheSdkExit()
    {
        var scene=Scene();
        var store=new GameSnapshotStore();
        store.SetTransportStations(scene.Map.Ferries!);
        var coordinator=new GuidanceCoordinator();
        using var runtime=new NavigationRuntime(guidance:coordinator);
        var host=new NavigationHostSession(coordinator,runtime,new(coordinator,new()),store);
        var before=Data(scene.Route,1200,Now);
        store.UpdateVehicle(before.Vehicle!);
        store.UpdateRoute(scene.Route);
        before=store.Capture(Now);
        host.Observe(before,Now,null);
        runtime.Process(before,scene.Map,Now);
        coordinator.Tick(before,Now);
        var series=Assert.Single(coordinator.Timeline.Sources.Single(p=>p.Source=="navigation").Sequences);
        var atPort=before.Vehicle! with{X=30,Z=1250,ReceivedAt=Now.AddSeconds(.2),SimulationTime=101};
        store.UpdateVehicle(atPort);
        var time=Now.AddSeconds(.4);
        store.UpdateVehicle(atPort with{X=10000,Z=0,ReceivedAt=time,SimulationTime=102});
        var arrived=store.Capture(time);
        Assert.NotNull(arrived.FerryArrival);
        Assert.True(host.Observe(arrived,time,null));
        runtime.Process(arrived,scene.Map,time);
        coordinator.Tick(arrived,time);
        Assert.False(coordinator.Scheduler.IsConsumed("navigation",SpeechSequence.EndTriggerId(series.Id)));
    }
}
