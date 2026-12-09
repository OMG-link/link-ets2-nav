using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
public sealed partial class LaneMergeDetectorTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Trait("Interface", "ManeuverPlayback")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RuntimeSchedulesMergeAndResumesRoadGuidanceAfterPassing(bool shortApproach)
    {
        var shape=Scene(shortApproach:shortApproach);var map=new TruckLib.ScsMap.Map();
        var incoming=Road.Add(map,new(0,0,700),new(0,0,shape.Edge.Points[0].Z),default);
        var outgoing=Road.Add(map,new(0,0,-10),new(0,0,-2010),default);
        var edge=shape.Edge with {StartNodeUid=incoming.ForwardNode.Uid,EndNodeUid=outgoing.Node.Uid,
            LanePaths=shape.Edge.LanePaths.Select(p=>p with {EntryNodeUid=incoming.ForwardNode.Uid,ExitNodeUid=outgoing.Node.Uid}).ToArray()};
        var nearby=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=[edge]};
        var now=new DateTimeOffset(2026,11,9,0,0,0,TimeSpan.Zero);
        var route=RouteSnapshot.Parse([new(incoming.Node.Uid,2310,100),new(incoming.ForwardNode.Uid,2120,90),
            new(outgoing.Node.Uid,2000,80),new(outgoing.ForwardNode.Uid,0,0)],now);
        GameDataSnapshot Data(double x,double z,DateTimeOffset time)=>new(new(x,0,z,0,15,2100,true,false,1,time),route,RouteAvailability.Available,"s",true){NavigationRoute=NavigationRouteState.Empty.Accept(route)};
        int sounds=0;var spoken=new List<string>();var runtime=new NavigationRuntime(log:line=>{spoken.Add(line);if(line.StartsWith("Navigation instruction:",StringComparison.Ordinal))sounds++;});
        var first=runtime.Process(Data(4.5,shortApproach?70:500,now),nearby,now);
        Assert.Contains(first.LaneMerges,m=>m.Kind==LaneMergeKind.LaneReduction);
        Assert.Equal(ManeuverKind.Destination,first.Next?.Kind);
        Assert.Contains(first.Upcoming,m=>m.AnnouncementMode==NavigationAnnouncementMode.DistancePreview);
        Assert.Contains(spoken,s=>s.Contains("车道合并，建议提前走左侧车道。"));
        runtime.Process(Data(1,10,now.AddSeconds(1)),nearby,now.AddSeconds(1));
        var after=runtime.Process(Data(0,-20,now.AddSeconds(2)),nearby,now.AddSeconds(2));
        Assert.DoesNotContain(after.LaneMerges,m=>m.PrefabUid==42);
        Assert.NotNull(after.LastSpoken);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void RebuildingAStaticPlanKeepsTheCompleteMergeEvent()
    {
        var scene=Scene();Assert.Single(new LaneMergeDetector().Find([scene.Edge],scene.Graph,scene.Plan));
    }
}
