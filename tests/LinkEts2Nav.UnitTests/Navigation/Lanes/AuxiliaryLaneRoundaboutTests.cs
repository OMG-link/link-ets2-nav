using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Lanes")]
public sealed class AuxiliaryLaneRoundaboutTests
{
    [Fact]
    public void MarkedRoundaboutVisitsAreExcludedBeforeOrdinaryComponentSelection()
    {
        var scene=Corridor([0,1],[2],[2]);
        var range=new RoundaboutRouteRange("known-ring",0,scene.Route.Length,0,scene.Route.Sum(RouteGeometry.Length),[]);
        var planner=new ComponentManeuverPlanner();
        Assert.Empty(planner.Build(scene.Route,scene.Graph,excludeVisit:range.ContainsVisit));
        Assert.Empty(planner.Issues);
    }

    private sealed record Scene(RouteEdge[] Route,RouteEdge[] Graph);

    private static Scene Corridor(int[] mainOrders,int[] addedOrders,int[] exitOrders,float length=200)
    {
        int count=mainOrders.Concat(addedOrders).Max()+1;
        PrefabLanePath Lane(ulong uid,ulong from,ulong to,int input,int output,int inputs,int outputs,
            int inputOrder,int outputOrder)=>new(uid,from,to,input,output,inputOrder,outputOrder,inputs,outputs,
                [(int)(uid*100)+input*10+output],[new(0,0,0),new(100,0,0)],100)
                {NativeBranchSignal=ForkSignal.None,CurveBlinkers=[LaneBlinker.NoBlinker],CurveStartPointIndices=[0]};
        var own=mainOrders.Select((order,i)=>Lane(1,10,11,i,order,mainOrders.Length,count,i,order)).ToArray();
        var side=addedOrders.Select((order,i)=>Lane(1,99,11,i,order,addedOrders.Length,count,i,order)).ToArray();
        var birth=new RouteEdge("prefab:1:0:1",10,11,[new(0,0,0),new(100,0,0)])
        {
            LanePaths=own,
            LaneConnections=[..own.Select(p=>new LaneConnection(10,p.EntryLane,11,p.ExitLane)),
                ..side.Select(p=>new LaneConnection(99,p.EntryLane,11,p.ExitLane))],
            JoinPriority=new(10,[],[],20,"fixture: selected road is the proven main entrance")
        };
        var sideBirth=new RouteEdge("prefab:1:2:1",99,11,[new(80,0,20),new(100,0,0)]){LanePaths=side};
        var road=new RouteEdge("corridor",11,20,[new(100,0,0),new(100+length,0,0)]);
        var otherOrders=Enumerable.Range(0,count).Except(exitOrders).ToArray();
        var info=new RoadForkInfo(20,count,
            [new(21,ForkSignal.None,exitOrders,exitOrders,[],true),new(22,ForkSignal.None,otherOrders,otherOrders,[],true)]);
        var exit=new RouteEdge("prefab:2:0:1",20,21,[new(100+length,0,0),new(150+length,0,20)])
            {LanePaths=exitOrders.Select((order,i)=>Lane(2,20,21,order,i,count,exitOrders.Length,order,i)).ToArray(),ForkInfo=info};
        var mainExit=new RouteEdge("prefab:2:0:2",20,22,[new(100+length,0,0),new(200+length,0,0)])
            {LanePaths=otherOrders.Select((order,i)=>Lane(2,20,22,order,i,count,otherOrders.Length,order,i)).ToArray(),ForkInfo=info};
        return new([birth,road,exit],[birth,sideBirth,road,exit,mainExit]);
    }
}
