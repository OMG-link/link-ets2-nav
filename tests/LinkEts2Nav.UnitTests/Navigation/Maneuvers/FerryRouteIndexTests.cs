using System.Numerics;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class FerryRouteIndexTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    private static (TruckLib.ScsMap.Map Map,Road Before,Road After,Ferry A,Ferry B) Scene()
    {
        var map=new TruckLib.ScsMap.Map();
        var before=Road.Add(map,Vector3.Zero,new(100,0,0),default);
        var after=Road.Add(map,new(10000,0,0),new(10200,0,0),default);
        var a = FerryMapFixture.AddPort(map, before.ForwardNode, new(140, 0, 0), "a");
        var b = FerryMapFixture.AddPort(map, after.Node, new(9960, 0, 0), "b");
        return(map,before,after,a,b);
    }
    private static RouteSnapshot Route(params ulong[] nodes)=>RouteSnapshot.Parse(nodes.Select((uid,i)=>new RouteNode(uid,(nodes.Length-i-1)*100,10)),Now);

    [Theory][InlineData(false)][InlineData(true)]
    public void OnlyOrderedActivationNodesAndALegalConnectionSelectThePortDirection(bool reverse)
    {
        var s=Scene();var ids=new[]{s.Before.Node.Uid,s.Before.ForwardNode.Uid,s.A.Node.Uid,s.B.Node.Uid,s.After.Node.Uid,s.After.ForwardNode.Uid};
        if(reverse)Array.Reverse(ids);
        var index=new FerryJourneyIndex(s.Map,[("a","b"),("b","a")],new Dictionary<string,string>{{"a","Port A"},{"b","Port B"}});
        var leg=Assert.Single(index.OnRoute(Route(ids)));
        Assert.Equal(reverse?"b":"a",leg.Source.Id);Assert.Equal(reverse?"a":"b",leg.Target.Id);
        Assert.Equal(reverse?s.After.Node.Uid:s.Before.ForwardNode.Uid,leg.EntranceUid);
        Assert.Equal(reverse?"Port B":"Port A",leg.Source.Name);
        Assert.Empty(index.OnRoute(Route(s.Before.Node.Uid,s.Before.ForwardNode.Uid,s.A.Node.Uid,999,s.B.Node.Uid,s.After.Node.Uid)));
        Assert.Empty(new FerryJourneyIndex(s.Map,[]).OnRoute(Route(ids)));
    }

    [Fact]
    public void MultipleActivationAliasesStillSelectTheSdkRouteInterfaces()
    {
        var scene=Scene();
        var index=new FerryJourneyIndex(scene.Map,[("a","b")]);
        var route=Route(scene.Before.Node.Uid,scene.Before.ForwardNode.Uid,scene.A.Node.Uid,scene.A.Uid,
            scene.B.Uid,scene.B.Node.Uid,scene.After.Node.Uid,scene.After.ForwardNode.Uid);
        var leg=Assert.Single(index.OnRoute(route));
        Assert.Equal((scene.Before.ForwardNode.Uid,scene.After.Node.Uid),(leg.EntranceUid,leg.ExitUid));
        Assert.Equal((1,6),(leg.EntranceIndex,leg.ExitIndex));
    }

    [Fact]
    public void RailConnectionsRetainTheirTypeAndMixedStationTypesAreRejected()
    {
        var s=Scene();s.A.TrainTransport=true;
        var index=new FerryJourneyIndex(s.Map,[("a","b")]);
        Assert.False(index.Connects(s.A.Node.Uid,s.B.Node.Uid));
        Assert.Single(index.ConnectionIssues);
        var route = Route(s.Before.ForwardNode.Uid,s.A.Node.Uid,s.B.Node.Uid,s.After.Node.Uid);
        Assert.Empty(index.OnRoute(route));
        s.B.TrainTransport = true;
        index = new(s.Map, [("a", "b")]);
        Assert.True(Assert.Single(index.OnRoute(route)).Source.Train);
        Assert.False(index.Connects(s.B.Node.Uid, s.A.Node.Uid));
    }
}
