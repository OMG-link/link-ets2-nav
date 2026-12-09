using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NavigationStructurePlanTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    private static (NearbyMapSnapshot Scene,RouteSnapshot Route) Scene()
    {
        var map=new TruckLib.ScsMap.Map();
        var incoming=Road.Add(map,new(0,0,0),new(0,0,700),default);
        var right=Road.Add(map,new(-30,0,730),new(-600,0,730),default);
        var straight=Road.Add(map,new(0,0,760),new(0,0,1300),default);
        RouteEdge[] links=[new("prefab:ABC:0:1",incoming.ForwardNode.Uid,right.Node.Uid,
            [new(0,0,700),new(0,0,710),new(-10,0,725),new(-30,0,730)])
            {Junction=new(2,2,1),NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=-Vector3.UnitX},
            new("prefab:ABC:0:2",incoming.ForwardNode.Uid,straight.Node.Uid,[new(0,0,700),new(0,0,760)])
            {Junction=new(2,2,1),NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=Vector3.UnitZ}];
        var route=RouteSnapshot.Parse([new(incoming.Node.Uid,1300,60),new(incoming.ForwardNode.Uid,600,30),
            new(right.Node.Uid,570,28),new(right.ForwardNode.Uid,0,0)],Now);
        return (new(map,[],[],[]){PrefabPaths=links},route);
    }
    private static GameDataSnapshot Data(RouteSnapshot route,float z,DateTimeOffset now)
        =>new(new(0,0,z,.5,15,1000,true,false,100,now),route,RouteAvailability.Available,"session",true){NavigationRoute=NavigationRouteState.Empty.Accept(route)};

    [Trait("Group", "Maneuvers")]
    [Fact]
    public void RepeatedPhysicalJunctionsRetainIndependentVisitSeriesAcrossPrefixTrimming()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();
        NavigationManeuver M(double distance)=>new("same-junction",ManeuverKind.TurnLeft,distance,"in","out"){EndDistanceMeters=distance+30};
        var initial=planner.Build("session","route",Now,0,[M(100),M(500)],true,false,false,scheduler,"frame");
        Assert.Equal(2,initial.Sequences.Count);
        var second=initial.Events.MaxBy(e=>e.AlongMeters)!;
        var trimmed=planner.Build("session","trimmed",Now,200,[M(300)],true,false,false,scheduler,"frame");
        Assert.Contains(trimmed.Events,e=>e.Id==second.Id&&e.AlongMeters==500);
    }

    [Trait("Group", "Maneuvers")]
    [Fact]
    public void RefinedPredecessorEndAlsoReanchorsTheFollowingFirstPreview()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();
        NavigationManeuver M(string id,double along)=>new(id,ManeuverKind.TurnLeft,along,"in","out"){EndDistanceMeters=along+40};
        planner.Build("session","route",Now,0,[M("first",1000),M("second",2000)],true,false,false,scheduler,"frame");
        var refined=planner.Build("session","route",Now,900,[M("first",40),M("second",1040)],true,false,false,scheduler,"frame");
        var second=Assert.Single(refined.Triggers,t=>t.Id.StartsWith("second")&&t.Kind==SpeechTriggerKind.Overview);
        Assert.Equal(980,second.AlongMeters);
    }
    private sealed class SilentPlayer:IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file,CancellationToken token)=>Task.CompletedTask;
    }

}
