using System.Numerics;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class FerryNavigationTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    private static (NearbyMapSnapshot Map,RouteSnapshot Route) Scene()
    {
        var map=new TruckLib.ScsMap.Map();
        var incoming=Road.Add(map,Vector3.Zero,new(0,0,1200),default);
        var outgoing=Road.Add(map,new(10000,0,100),new(10000,0,1000),default);
        var a = FerryMapFixture.AddPort(map, incoming.ForwardNode, new(30, 0, 1250), "a");
        var b = FerryMapFixture.AddPort(map, outgoing.Node, new(10000, 0, 0), "b");
        var route=RouteSnapshot.Parse(new[]{incoming.Node.Uid,incoming.ForwardNode.Uid,a.Node.Uid,b.Node.Uid,outgoing.Node.Uid,outgoing.ForwardNode.Uid}
            .Select((id,i)=>new RouteNode(id,(5-i)*10000,100)),Now);
        var ferry=new FerryJourneyIndex(map,[("a","b")],new Dictionary<string,string>{{"a","Port A"},{"b","Port B"}});
        return(new(map,[],[],[]){Ferries=ferry},route);
    }
    private static GameDataSnapshot Data(RouteSnapshot route,float z,DateTimeOffset now)
        =>new(new(0,0,z,.5,10,1000,true,false,100,now),route,RouteAvailability.Available,"session",true){NavigationRoute=NavigationRouteState.Empty.Accept(route)};

    [Trait("Group", "Maneuvers")]
    [Fact]
    public void FerryPassageKeepsBothOriginalNamesAndIndependentGenericWording()
    {
        var speech=FerryNavigationPrompts.Passage("Port A","Port B");
        Assert.Equal("Port A",speech.First);
        Assert.Equal("Port B",speech.Second);
        Assert.Equal(FerryNavigationPrompts.Generic,speech.GenericText);
    }
}
