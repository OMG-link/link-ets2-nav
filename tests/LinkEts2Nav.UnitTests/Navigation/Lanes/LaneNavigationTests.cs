using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Lanes")]
public sealed class LaneNavigationTests
{
    private static PrefabLanePath Lane(ulong entry,ulong exit,int from,int to,int curve,double length=20)
        => new(1,entry,exit,from,to,from,to,3,3,[curve],[new(from,0,0),new(to,0,20)],length);
    private static RouteEdge Edge(string id,ulong entry,ulong exit,params PrefabLanePath[] paths)
        => new(id,entry,exit,[new(0,0,0),new(0,0,20)]){LanePaths=paths};
    [Fact]
    public void SelectsWholeRouteToKeepTheRequiredLaneRatherThanShortestLocalChoice()
    {
        var first=Edge("prefab:A:0:1",10,20,Lane(10,20,0,0,1,10),Lane(10,20,0,2,2,30));
        var road=Edge("road",20,30);
        var second=Edge("prefab:B:0:1",30,40,Lane(30,40,2,1,7));
        var plan=new LaneRoutePlanner().Build([first,road,second]);
        Assert.True(plan.Complete);Assert.Equal(2,plan.Sections[0].Path.ExitLane);
        Assert.Equal(7,Assert.Single(plan.Sections[1].Path.CurveIndices));
        Assert.True(Assert.Single(plan.Transfers).SameLaneVerified);
        Assert.Equal("road",Assert.Single(plan.Transfers[0].RoadIds));
    }
    [Fact]
    public void LocalReferencesCanDisagreeAtTheSeamWhileAnotherNativePathProvesPassage()
    {
        var shortLane=Lane(10,20,0,0,1,10) with{Points=[Vector3.Zero,new(0,0,20)]};
        var longLane=Lane(10,20,2,2,2,30) with{Points=[new(20,0,0),new(20,0,20)]};
        var continuation=Lane(20,30,2,2,3) with{PrefabUid=2,Points=[new(20,0,20),new(20,0,40)]};
        var first=Edge("prefab:A:0:1",10,20,shortLane,longLane);
        var second=Edge("prefab:B:0:1",20,30,continuation);
        var route=RouteSnapshot.Parse([new(10,40,4),new(20,20,2),new(30,0,0)],DateTimeOffset.UnixEpoch);
        var map=new TruckLib.ScsMap.Map();
        var nearby=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=[first,second]};
        using var source=new RoadPathSource(nearby,confirmInOrder:true);
        var proved=Assert.Single(source.GetRouteComponents(route, 0));
        var reference=new RouteReferenceStructure(proved.WithReferences((edge,_)=>RouteReferenceStructure.Reference(nearby,edge)));
        Assert.Same(longLane,new LaneRoutePlanner().Build(proved).Sections[0].Path);
        Assert.Same(shortLane,reference.Lanes[0].Path);
        Assert.Same(continuation,reference.Lanes[1].Path);
        Assert.False(LaneRouteConnections.Between(reference.Lanes[0].Path,reference.Lanes[1].Path,adjacent:true).Possible);
        Assert.Equal(10,reference.Project(0,new(0,0,10))!.Along);
        using var blocked=new RoadPathSource(nearby with{PrefabPaths=[first with{LanePaths=[shortLane]},second]},confirmInOrder:true);
        Assert.Single(Assert.Single(blocked.GetRouteComponents(route, 0)));
        Assert.IsType<MapQueryFailure>(Assert.Single(blocked.MapIssues));
    }

    [Fact]
    public void ParallelRoadLaneChangeIsExplicitAndLowerPriorityThanNativeContinuity()
    {
        var plan=new LaneRoutePlanner().Build([Edge("prefab:A:0:1",10,20,Lane(10,20,0,0,1)),
            Edge("road",20,30),Edge("prefab:B:0:1",30,40,Lane(30,40,2,1,7))]);
        Assert.True(plan.Complete);Assert.False(Assert.Single(plan.Transfers).SameLaneVerified);
        Assert.True(plan.Transfers[0].AllowedLaneChange);
        Assert.Equal(2,plan.Sections.Count);
    }
    [Fact]
    public void AdjacentPrefabsCannotTeleportAcrossLanes()
    {
        var plan=new LaneRoutePlanner().Build([Edge("prefab:A:0:1",10,20,Lane(10,20,0,0,1)),
            Edge("prefab:B:0:1",20,30,Lane(20,30,2,1,7))]);
        Assert.False(plan.Complete);Assert.Empty(plan.Sections);
    }
    [Fact]
    public void MissingLaneGraphIsNotInvented()
    {
        Assert.False(new LaneRoutePlanner().Build([Edge("prefab:A:0:1",10,20)]).Complete);
    }
    [Fact]
    public void RepeatedPhysicalEdgesKeepSeparateRouteVisitIdentities()
    {
        var edge=Edge("prefab:A:0:1",10,20,Lane(10,20,0,0,1));
        var loop=Edge("road-loop",20,10);
        var plan=new LaneRoutePlanner().Build([edge,loop,edge]);
        Assert.True(plan.Complete);
        Assert.Equal(new[]{0,2},plan.Sections.Select(s=>s.SourceVisitIndex));
        Assert.All(plan.Sections,s=>Assert.Equal(edge.Id,s.EdgeId));
    }
#if DEBUG
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WrongLaneBoundaryViolatesTheEntryContractBeforePositionOrCacheProcessing(bool wrongEntry)
    {
        var planner=new LaneRoutePlanner();var edge=Edge("prefab:A:0:1",10,20,Lane(10,20,0,0,1));
        RouteEdge[] route=[edge];Assert.True(planner.Build(route).Complete);
        route[0]=edge with{LanePaths=[Lane(wrongEntry?99UL:10UL,wrongEntry?20UL:99UL,0,0,1)]};
        var failure=Assert.Throws<NavigationContractException>(()=>planner.Build(route));
        Assert.Contains("prefab:A:0:1",failure.Message);
    }
#endif
    [Fact]
    public void DiscontinuousRouteIsInvalidInputRatherThanAnIncompletePlan()
    {
        var planner=new LaneRoutePlanner();
        var failure=Assert.Throws<ArgumentException>(()=>planner.Build([Edge("a",1,2),Edge("b",3,4)]));
        Assert.Equal("route",failure.ParamName);
    }
    [Fact]
    public void DiscontinuousHistoryIsRejectedBeforeReusingTheCachedStaticPlan()
    {
        var planner=new LaneRoutePlanner();
        RouteEdge[] route=[Edge("roadA",1,2),Edge("roadB",2,3),Edge("prefab:A:0:1",3,4,Lane(3,4,0,0,1))];
        Assert.True(planner.Build(route).Complete);
        route[1]=route[1] with{StartNodeUid=99};
        Assert.Throws<ArgumentException>(()=>planner.Build(route));
    }
    [Fact]
    public void BuildsAllLaneChainsWithExactNativeCurveIndices()
    {
        var map=new TruckLib.ScsMap.Map();var a=map.AddNode(Vector3.Zero,true);var b=map.AddNode(new(0,0,-40),false);
        var prefab=new Prefab{Uid=123,Nodes=[a,b]};
        var descriptor=new PrefabDescriptor {Nodes=[new ControlNode{Position=Vector3.Zero,InputLines=[0,1],OutputLines=[]},
            new ControlNode{Position=new(0,0,-40),InputLines=[],OutputLines=[2,3]}],NavCurves=[
            Curve(-2,0,-20,2),Curve(2,0,-20,3),Curve(-2,-20,-40),Curve(2,-20,-40)]};
        descriptor.NavCurves[0].Blinker=TruckLib.Models.Ppd.BlinkerType.RightBlinker;
        descriptor.NavCurves[2].Blinker=TruckLib.Models.Ppd.BlinkerType.NoBlinkerForced;
        var path=Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
        Assert.Equal(2,path.LanePaths.Count);
        Assert.Equal(-Vector3.UnitZ,path.NativeEntryTangent);
        Assert.Equal(-Vector3.UnitZ,path.NativeExitTangent);
        Assert.Contains(path.LanePaths,p=>p.CurveIndices.SequenceEqual(new[]{0,2})&&p.EntryLane==0&&p.ExitLane==0);
        Assert.Contains(path.LanePaths,p=>p.CurveIndices.SequenceEqual(new[]{1,3})&&p.EntryLane==1&&p.ExitLane==1);
        Assert.Equal(new[]{LaneBlinker.Right,LaneBlinker.NoBlinkerForced},path.LanePaths.Single(p=>p.EntryLane==0).CurveBlinkers);
        Assert.All(path.LanePaths,p=>{Assert.Equal(40,p.LengthMeters,2);Assert.Equal(a.Uid,p.EntryNodeUid);Assert.Equal(b.Uid,p.ExitNodeUid);});
        prefab.ChangeOrigin(1);
        var rotated=Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
        Assert.Equal(2,rotated.LanePaths.Count);
        Assert.All(rotated.LanePaths,p=>{Assert.Equal(a.Uid,p.EntryNodeUid);Assert.Equal(b.Uid,p.ExitNodeUid);});
        Assert.Equal(new[]{LaneBlinker.Right,LaneBlinker.NoBlinkerForced},rotated.LanePaths.Single(p=>p.EntryLane==0).CurveBlinkers);
    }

    [Fact]
    public void NativeInterfaceOrdersKeepPhysicalSlotsThatPlayerAccessRemoves()
    {
        var map = new TruckLib.ScsMap.Map();
        var a = map.AddNode(Vector3.Zero, true);
        var b = map.AddNode(new(0, 0, -40), false);
        var prefab = new Prefab { Uid = 123, Nodes = [a, b] };
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new ControlNode { Position = a.Position, InputLines = [1, -1, 0], OutputLines = [] },
                new ControlNode { Position = b.Position, InputLines = [], OutputLines = [3, -1, 2] }],
            NavCurves = [Curve(-2, 0, -20, 2), Curve(2, 0, -20, 3), Curve(-2, -20, -40), Curve(2, -20, -40)]
        };
        var ports = Assert.IsType<PrefabInterfaceLanes>(PrefabPathGeometry.ReadInterfaceLanes(prefab, descriptor));
        var original = Assert.Single(PrefabPathGeometry.Build(prefab, descriptor));
        Assert.False(ports.Inputs.ContainsKey((a.Uid, 1)));
        Assert.False(ports.Outputs.ContainsKey((b.Uid, 1)));
        Assert.All(original.LanePaths, lane =>
        {
            Assert.Equal((lane.EntryOrder, lane.EntryLaneCount), ports.Inputs[(a.Uid, lane.EntryLane)]);
            Assert.Equal((lane.ExitOrder, lane.ExitLaneCount), ports.Outputs[(b.Uid, lane.ExitLane)]);
        });
        Assert.NotEqual(0, ports.Inputs[(a.Uid, 0)].Order);

        var projected = PrefabPlayerAccess.Project(descriptor, [false, true, false, true]);
        var permitted = Assert.Single(Assert.Single(PrefabPathGeometry.Build(prefab, projected.Descriptor)).LanePaths);
        Assert.Equal((0, 0, 1, 1), (permitted.EntryLane, permitted.ExitLane, permitted.EntryLaneCount, permitted.ExitLaneCount));
        Assert.Equal((1, 2), ports.Inputs[(a.Uid, permitted.EntryLane)]);
        Assert.Equal((1, 2), ports.Outputs[(b.Uid, permitted.ExitLane)]);
    }

    [Fact]
    public void RouteSelectionHasNoVehicleAnchorAndReusesTheSameCompletePlan()
    {
        var left=Lane(10,20,0,0,1,10) with {Points=[new(0,0,20),new(0,0,40)]};
        var right=Lane(10,20,1,0,2,30) with {Points=[new(3.5f,0,20),new(0,0,40)]};
        var road=new RouteEdge("road",5,10,[new(0,0,0),new(0,0,20)]);
        var edge=Edge("prefab:A:0:1",10,20,left,right);
        RouteEdge[] route=[road,edge];var planner=new LaneRoutePlanner();
        var chosen=planner.Build(route);
        Assert.Equal(0,Assert.Single(chosen.Sections).Path.EntryLane);
        Assert.Same(chosen,planner.Build(route));
        Assert.Equal(1,chosen.Sections[0].SourceVisitIndex);
    }
    [Fact]
    public void AdjacentParallelLaneChangeIsExplicitVirtualConnection()
    {
        var a=Lane(10,20,0,0,1) with {Points=[new(0,0,0),new(0,0,20)]};
        var b=Lane(20,30,1,1,2) with {Points=[new(3.5f,0,20),new(3.5f,0,40)]};
        var plan=new LaneRoutePlanner().Build([Edge("prefab:A:0:1",10,20,a),Edge("prefab:B:0:1",20,30,b)]);
        Assert.True(plan.Complete);Assert.True(Assert.Single(plan.Transfers).AllowedLaneChange);
        Assert.False(plan.Transfers[0].SameLaneVerified);
    }

    [Fact]
    public void CrossingTwoLanesEqualsTwoAdjacentSwitchesAndLengthBreaksTie()
    {
        var a=Edge("prefab:A:0:1",10,20,Lane(10,20,0,0,1));
        var b=Edge("prefab:B:0:1",30,40,Lane(30,40,2,0,2,100),Lane(30,40,1,1,3,10));
        var c=Edge("prefab:C:0:1",50,60,Lane(50,60,0,0,4));
        var plan=new LaneRoutePlanner().Build([a,Edge("road1",20,30),b,Edge("road2",40,50),c]);
        Assert.Equal(1,plan.Sections[1].Path.EntryLane);
        Assert.Equal(2,plan.Transfers.Sum(t=>Math.Abs(t.FromLane-t.ToLane)));
    }

    private static NavCurve Curve(float x,float start,float end,int? next=null)
    {
        var c=new NavCurve{StartPosition=new(x,0,start),EndPosition=new(x,0,end),Length=Math.Abs(end-start),
            StartRotation=Quaternion.Identity,EndRotation=Quaternion.Identity};
        if(next.HasValue)c.NextLines.Add(next.Value);return c;
    }
}
