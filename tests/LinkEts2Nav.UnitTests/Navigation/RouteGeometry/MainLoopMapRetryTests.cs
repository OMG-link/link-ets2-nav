using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;

public sealed partial class MainLoopMapRetryTests
{
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void RouteQueryCacheReusesValidRoutesWithTheSameUidRevision()
    {
        var map=new TruckLib.ScsMap.Map();var a=Road.Add(map,Vector3.Zero,new(100,0,0),default);var b=a.Append(new(200,0,0));
        var valid=RouteSnapshot.Parse([new(a.Node.Uid,200,0),new(a.ForwardNode.Uid,100,0),new(b.ForwardNode.Uid,0,0)],DateTimeOffset.UtcNow);
        var refreshed=RouteSnapshot.Parse([new(a.Node.Uid,400,0),new(a.ForwardNode.Uid,200,0),new(b.ForwardNode.Uid,0,0)],DateTimeOffset.UtcNow);
        Assert.Equal(valid.Revision,refreshed.Revision);
        var owner=new MapRetryCoordinator();owner.Adopt(new(map,[],[],[]),1);
        using var source=new RoadPathSource(map,retries:owner);
        var components=source.GetRouteComponents(valid, 0);
        Assert.Equal(2,Assert.Single(components).Count);
        Assert.Same(components,source.GetRouteComponents(refreshed, 0));
        using var another=new RoadPathSource(map,retries:owner);
        Assert.Equal(2,Assert.Single(another.GetRouteComponents(refreshed, 0)).Count);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void AnExplicitFerryLegIsANormalBreakBetweenTwoKnownDrivableComponents()
    {
        var map=new TruckLib.ScsMap.Map();var before=Road.Add(map,Vector3.Zero,new(100,0,0),default);var after=Road.Add(map,new(100000,0,0),new(100100,0,0),default);
        FerryMapFixture.AddPort(map, before.ForwardNode, new(101, 0, 0), "a");
        FerryMapFixture.AddPort(map, after.Node, new(99999, 0, 0), "b");
        var ferries=new FerryJourneyIndex(map,[("a","b")]);var owner=new MapRetryCoordinator();
        owner.Adopt(new(map,[],[],[]){Ferries=ferries},1);
        var route=RouteSnapshot.Parse([new(before.Node.Uid,1000,0),new(before.ForwardNode.Uid,900,0),new(after.Node.Uid,100,0),new(after.ForwardNode.Uid,0,0)],DateTimeOffset.UtcNow);
        using var source=new RoadPathSource(map,retries:owner,ferries:ferries);
        Assert.Equal(2,source.GetRouteComponents(route, 0).Count);Assert.Empty(source.MapIssues);
    }
}
