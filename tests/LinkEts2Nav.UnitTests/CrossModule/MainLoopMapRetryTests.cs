using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;

public sealed partial class MainLoopMapRetryTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Trait("Interface", "RouteTrafficRules")]
    [Fact]
    public void SignWaitsReleaseDepartedComponentsAndReevaluationRegistersAfterReset()
    {
        var token = TestContext.Current.CancellationToken;
        var coordinator = new MapRetryCoordinator();
        var waits = new SignProjectionWaits(coordinator);
        const ulong owner = 11;
        const string key = "sign-projection:000000000000000B";
        var source = Window();
        source.Map.MapItems.Add(owner, new Road { Uid = owner });
        source = source with
        {
            PendingSignProjections = new Dictionary<ulong, MissingMapObjects>
            {
                [owner] = new([new MapObjectKey(MapObjectKind.PublishedItem, 21)], "neighbor sign")
            }
        };

        waits.BeforeAdopt(source);
        coordinator.Adopt(source, 1);
        waits.AfterAdopt(source);
        using var prior = coordinator.Query<SpeedLimitData>(key,
            _ => throw new InvalidOperationException("Expected a registered sign wait."), token).Retry!;

        coordinator.Reset(clearWindow: false);
        Assert.False(prior.Capture().Active);
        waits.AfterAdopt(source);
        using (var renewed = coordinator.Query<SpeedLimitData>(key,
            _ => throw new InvalidOperationException("Expected a replacement sign wait."), token).Retry!)
            Assert.True(renewed.Capture().Active);

        var departed = Window();
        waits.BeforeAdopt(departed);
        coordinator.Adopt(departed, 2);
        waits.AfterAdopt(departed);
        var fresh = coordinator.Query(key, _ => MapQueryResult<SpeedLimitData>.Ready(departed.SpeedLimits), token);
        Assert.Null(fresh.Retry);
        Assert.Same(departed.SpeedLimits, fresh.Result.Value);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Fact]
    public void ARealRoadQueryRetainsItsLocalPathThenConsumesTheNewWindowResultAsAWhole()
    {
        var full=new TruckLib.ScsMap.Map();var a=Road.Add(full,Vector3.Zero,new(100,0,0),default);var b=a.Append(new(200,0,0));
        var partial=new TruckLib.ScsMap.Map();partial.MapItems.Add(a.Uid,a);foreach(var n in full.Nodes)partial.Nodes.Add(n.Key,n.Value);
        var route=RouteSnapshot.Parse([new(a.Node.Uid,200,0),new(a.Node.Uid,200,0),new(a.ForwardNode.Uid,100,0),new(b.ForwardNode.Uid,50,0),new(123456,0,0)],DateTimeOffset.UtcNow);
        var owner=new MapRetryCoordinator();var first=new NearbyMapSnapshot(partial,[],[],[]){Retries=owner};owner.Adopt(first,1);
        var old=new RoadPathSource(partial,retries:owner);Assert.Single(Assert.Single(old.GetRouteComponents(route)));
        Assert.Contains(old.MapIssues.OfType<MissingMapObjects>(),m=>m.Keys.Contains(new(MapObjectKind.Item,b.Uid)));
        // Clearing/replacing navigation can repeat the same UID chain in the
        // same map window; its canceled wait must be registered again.
        owner.Reset(false);old.GetRouteComponents(route);Assert.Equal(2,old.RouteStructureBuildCount);
        int lookups=0;
        var next=new NearbyMapSnapshot(full,[],[],[]){Retries=owner,MissingConnection=uid=>{lookups++;return GameDataManager.DescribeMissingNativeObjects(full,uid);}};
        owner.Adopt(next,2);int completedLookups=lookups;old.Dispose();Assert.True(completedLookups>0);
        using var current=new RoadPathSource(full,retries:owner);
        var completed=Assert.Single(current.GetRouteComponents(route));
        Assert.Equal(2,completed.Count);Assert.Equal([0,1],current.SourceNodeIndices(completed));
        Assert.Equal(0,current.FirstLiveVisit(completed,1));Assert.Equal(1,current.FirstLiveVisit(completed,2));
        Assert.Equal(1,current.GetRouteEntry(route,1)!.VisitIndex);
        Assert.Contains(current.MapIssues.OfType<MissingMapObjects>(),m=>m.Keys.Contains(new(MapObjectKind.Node,123456)));
        Assert.Equal(completedLookups,lookups);Assert.Single(Assert.Single(old.GetRouteComponents(route)));
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Fact]
    public void RouteQueryCacheReusesValidRoutesWithTheSameUidRevision()
    {
        var map=new TruckLib.ScsMap.Map();var a=Road.Add(map,Vector3.Zero,new(100,0,0),default);var b=a.Append(new(200,0,0));
        var valid=RouteSnapshot.Parse([new(a.Node.Uid,200,0),new(a.ForwardNode.Uid,100,0),new(b.ForwardNode.Uid,0,0)],DateTimeOffset.UtcNow);
        var refreshed=RouteSnapshot.Parse([new(a.Node.Uid,400,0),new(a.ForwardNode.Uid,200,0),new(b.ForwardNode.Uid,0,0)],DateTimeOffset.UtcNow);
        Assert.Equal(valid.Revision,refreshed.Revision);
        var owner=new MapRetryCoordinator();owner.Adopt(new(map,[],[],[]),1);
        using var source=new RoadPathSource(map,retries:owner);
        var components=source.GetRouteComponents(valid);
        Assert.Equal(2,Assert.Single(components).Count);
        Assert.Same(components,source.GetRouteComponents(refreshed));
        using var another=new RoadPathSource(map,retries:owner);
        Assert.Equal(2,Assert.Single(another.GetRouteComponents(refreshed)).Count);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "MapPublicationRouteQuery")]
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
        Assert.Equal(2,source.GetRouteComponents(route).Count);Assert.Empty(source.MapIssues);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Fact]
    public void AComponentDependencyDiscoveredAfterRouteMatchingBelongsToThatSameRouteOperation()
    {
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,Vector3.Zero,new(100,0,0),default);
        var route=RouteSnapshot.Parse([new(road.Node.Uid,100,0),new(road.ForwardNode.Uid,0,0)],DateTimeOffset.UtcNow);
        var owner=new MapRetryCoordinator();owner.Adopt(new(map,[],[],[]),1);
        var source=new RoadPathSource(map,retries:owner);Assert.Single(Assert.Single(source.GetRouteComponents(route)));
        source.ReportMapIssue(new MissingMapObjects([Needed],"500m component source"));
        var next=new TruckLib.ScsMap.Map();foreach(var n in map.Nodes)next.Nodes.Add(n.Key,n.Value);foreach(var i in map.MapItems)next.MapItems.Add(i.Key,i.Value);
        next.MapItems.Add(Needed.Uid,new Prefab{Uid=Needed.Uid});owner.Adopt(new(next,[],[],[]),2);source.Dispose();
        using var current=new RoadPathSource(next,retries:owner);Assert.Single(Assert.Single(current.GetRouteComponents(route)));Assert.Empty(current.MapIssues);
    }
}
