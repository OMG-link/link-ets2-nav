using LinkEts2Nav.Map;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using System.Numerics;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;

public sealed partial class MapIdentifierTests
{
    [Trait("Group", "MapData")]
    [Fact]
    public void DestinationRequiresUniqueExplicitParentCompanyAndNeverUsesNearestYard()
    {
        var a=new Prefab{Uid=10,Nodes=[new Node{Uid=30}]};var b=new Prefab{Uid=20,Nodes=[new Node{Uid=40}]};
        var company=new CompanyPlace(50,10,"brand","city","Reliable Name");
        var index=new CompanyPlaceIndex([company],[a,b]);
        Assert.Equal(company,index.AtTerminal(30));Assert.Null(index.AtTerminal(40));Assert.Null(index.AtTerminal(99));
        Assert.Null(new CompanyPlaceIndex([company,company with{Uid=51}],[a]).AtTerminal(30));
        Assert.Null(new CompanyPlaceIndex([company with{DisplayName=null}],[a]).AtTerminal(30));
    }
    [Trait("Group", "MapData")]
    [Fact]
    public void MissingNativeRoadNameIsUnresolvedAndExplicitNamesPreserveDirections()
    {
        var road=new Road{Uid=10};var prefab=new Prefab{Uid=20};
        var index=new RoadNameIndex([road,prefab],[new(20,RoadNameStatus.Found,"verified-physical-binding","First Road",EntryNodeUid:30),new(20,RoadNameStatus.Found,"verified-physical-binding","Second Road",EntryNodeUid:40)]);
        Assert.Equal(RoadNameStatus.Unresolved,index.Query(10).Status);Assert.Equal(RoadNameStatus.Unresolved,index.Query(99).Status);
        Assert.Equal(2,index.Query(20).Labels.Count);Assert.Equal(RoadNameStatus.Found,index.Query(20).Status);
        Assert.Equal(RoadNameStatus.Unnamed,new RoadNameIndex([road],[new(10,RoadNameStatus.Unnamed,"verified-empty-road-name")]).Query(10).Status);
        Assert.Throws<ArgumentException>(()=>new RoadNameIndex([road],[new(10,RoadNameStatus.Found,"nearby-sign")]));
    }
}
