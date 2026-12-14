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
        using var prior = coordinator.Query<RoadTrafficRuleData>(key,
            _ => throw new InvalidOperationException("Expected a registered sign wait."), token).Retry!;

        coordinator.Reset(clearWindow: false);
        Assert.False(prior.Capture().Active);
        waits.AfterAdopt(source);
        using (var renewed = coordinator.Query<RoadTrafficRuleData>(key,
            _ => throw new InvalidOperationException("Expected a replacement sign wait."), token).Retry!)
            Assert.True(renewed.Capture().Active);

        var departed = Window();
        waits.BeforeAdopt(departed);
        coordinator.Adopt(departed, 2);
        waits.AfterAdopt(departed);
        var fresh = coordinator.Query(key, _ => MapQueryResult<RoadTrafficRuleData>.Ready(departed.RoadTrafficRules), token);
        Assert.Null(fresh.Retry);
        Assert.Same(departed.RoadTrafficRules, fresh.Result.Value);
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
        var old=new RoadPathSource(partial,retries:owner);Assert.Single(Assert.Single(old.GetRouteComponents(route, 0)));
        Assert.Contains(old.MapIssues.OfType<MissingMapObjects>(),m=>m.Keys.Contains(new(MapObjectKind.Item,b.Uid)));
        // Clearing/replacing navigation can repeat the same UID chain in the
        // same map window; its canceled wait must be registered again.
        owner.Reset(false);old.GetRouteComponents(route, 0);Assert.Equal(2,old.RouteStructureBuildCount);
        int lookups=0;
        var next=new NearbyMapSnapshot(full,[],[],[]){Retries=owner,MissingConnection=uid=>{lookups++;return GameDataManager.DescribeMissingNativeObjects(full,uid);}};
        owner.Adopt(next,2);int completedLookups=lookups;old.Dispose();Assert.True(completedLookups>0);
        using var current=new RoadPathSource(full,retries:owner);
        var completed=Assert.Single(current.GetRouteComponents(route, 0));
        Assert.Equal(2,completed.Count);Assert.Equal([0,1],completed.SourceNodeIndices);
        Assert.Equal(0,current.FirstLiveVisit(completed,1));Assert.Equal(1,current.FirstLiveVisit(completed,2));
        Assert.Equal(1,current.GetRouteEntry(route,1)!.VisitIndex);
        Assert.Contains(current.MapIssues.OfType<MissingMapObjects>(),m=>m.Keys.Contains(new(MapObjectKind.Node,123456)));
        Assert.Equal(completedLookups,lookups);Assert.Single(Assert.Single(old.GetRouteComponents(route, 0)));
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Fact]
    public void AComponentDependencyDiscoveredAfterRouteMatchingBelongsToThatSameRouteOperation()
    {
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,Vector3.Zero,new(100,0,0),default);
        var route=RouteSnapshot.Parse([new(road.Node.Uid,100,0),new(road.ForwardNode.Uid,0,0)],DateTimeOffset.UtcNow);
        var owner=new MapRetryCoordinator();owner.Adopt(new(map,[],[],[]),1);
        var source=new RoadPathSource(map,retries:owner);Assert.Single(Assert.Single(source.GetRouteComponents(route, 0)));
        source.ReportMapIssue(new MissingMapObjects([Needed],"500m component source"));
        var next=new TruckLib.ScsMap.Map();foreach(var n in map.Nodes)next.Nodes.Add(n.Key,n.Value);foreach(var i in map.MapItems)next.MapItems.Add(i.Key,i.Value);
        next.MapItems.Add(Needed.Uid,new Prefab{Uid=Needed.Uid});owner.Adopt(new(next,[],[],[]),2);source.Dispose();
        using var current=new RoadPathSource(next,retries:owner);Assert.Single(Assert.Single(current.GetRouteComponents(route, 0)));Assert.Empty(current.MapIssues);
    }
}
