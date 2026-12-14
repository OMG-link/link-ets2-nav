using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
using GameMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "RouteGeometry")]
public sealed class RoadPathSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 0, 0, 0, TimeSpan.Zero);
    private static Vector3 Point(float x, float z = 0, float y = 0) => new(x, y, z);
    private static Road AddRoad(GameMap map, Vector3 start, Vector3 end) =>
        Road.Add(map, start, end, default);
    private static RouteSnapshot Route(params (ulong Uid, float Distance)[] nodes) =>
        RouteSnapshot.Parse(nodes.Select(node => new RouteNode(node.Uid, node.Distance, node.Distance / 20)), Now);

    private static (GameMap Map,Road[] Roads,RouteSnapshot Route) LongLoadedRoute()
    {
        var map=new GameMap();var roads=new List<Road>{AddRoad(map,Point(0),Point(1000))};
        for(int i=2;i<=10;i++)roads.Add(roads[^1].Append(Point(i*1000)));
        var nodes=new[]{(roads[0].Node.Uid,10000f)}.Concat(roads.Select((r,i)=>(r.ForwardNode.Uid,(float)(9000-i*1000)))).ToArray();
        return(map,roads.ToArray(),Route(nodes));
    }

    [Fact]
    public void SameDistanceDifferentUidOrConflictingRepeatedNodeIsNotSilentlyRemoved()
    {
        var map=new GameMap();var road=AddRoad(map,Point(0),Point(500));
        Assert.Throws<InvalidRouteOrderException>(() =>
            Route((road.Node.Uid,500),(999,500),(road.ForwardNode.Uid,0)));
        Assert.Throws<InvalidRouteOrderException>(() =>
            Route((road.Node.Uid,500),(road.Node.Uid,600),(road.ForwardNode.Uid,0)));
    }

    [Fact]
    public void NavigationGraphPreservesRoadTypeInBothTravelDirections()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        road.RoadType = new TruckLib.Token("highway");
        var graph = new RoadPathSource(map).GetNavigationGraph();
        Assert.Equal(2, graph.Count);
        Assert.All(graph, edge => Assert.Equal("highway", edge.RoadType));
        var forward = Assert.Single(graph, edge => edge.StartNodeUid == road.Node.Uid);
        var reverse = Assert.Single(graph, edge => edge.StartNodeUid == road.ForwardNode.Uid);
        Assert.Equal(forward.Points.Reverse(), reverse.Points);
        Assert.Equal(forward.EndNodeUid, reverse.StartNodeUid);
        Assert.Equal(forward.StartNodeUid, reverse.EndNodeUid);
    }

    [Fact]
    public void NoRouteChoosesOnlyCurrentRoadAndOrientsItFromVehicleHeading()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(500));
        road.Append(Point(1000));
        var route = Route();
        var selected = Assert.Single(new RoadPathSource(map).FindLocalPassages(Point(400), -Vector3.UnitX));
        Assert.Equal(road.Uid.ToString("X16"), selected.Id);
        Assert.Equal(road.ForwardNode.Uid, selected.StartNodeUid);
    }

    [Fact]
    public void NoRouteAtSimpleJoinRetainsUniqueContinuation()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(250));
        road.Append(Point(500));
        var route = Route();
        Assert.Equal(2, new RoadPathSource(map).FindLocalPassages(Point(250), Vector3.UnitX).Count);
    }

    [Fact]
    public void NoRouteBetweenEquallyCloseParallelRoadsIsUncertain()
    {
        var map = new GameMap();
        AddRoad(map, Point(0), Point(500));
        AddRoad(map, Point(0, 4), Point(500, 4));
        var route = Route();
        Assert.Empty(new RoadPathSource(map).FindLocalPassages(Point(100, 2), Vector3.UnitX));
    }

    [Fact]
    public void NoRouteStopsBeforeAmbiguousRoadSuccessor()
    {
        var map = new GameMap();
        var first = AddRoad(map, Point(0), Point(200));
        first.Append(Point(500));
        var branch = AddRoad(map, Point(200), Point(200, 300));
        branch.Node = first.ForwardNode;
        var route = Route();
        Assert.Single(new RoadPathSource(map).FindLocalPassages(Point(50), Vector3.UnitX));
    }

    [Fact]
    public void NoRouteExtensionHasBoundedForwardHorizon()
    {
        var map = new GameMap();
        var road = AddRoad(map, Point(0), Point(100));
        for (int i = 2; i <= 20; i++) road = road.Append(Point(i * 100));
        var route = Route();
        var path = new RoadPathSource(map).FindLocalPassages(Point(50), Vector3.UnitX);
        Assert.InRange(path.Count, 10, 11);
        Assert.True(path[^1].Points[^1].X <= 1100.1f);
    }




    [Fact]
    public void NoRouteJoinRejectsHeadingPerpendicularToItsLocalTangents()
    {
        var map = new GameMap();
        var first = AddRoad(map, Point(0), Point(250));
        first.Append(Point(250, 250));
        Assert.Empty(new RoadPathSource(map).FindLocalPassages(Point(250), Vector3.Normalize(new Vector3(1, 0, -1))));
    }
    [Fact]
    public void SingleNodeRetainsTheExistingNoGeometrySemantics()
    {
        var map=new GameMap();var road=AddRoad(map,Point(0),Point(500));
        var route=RouteSnapshot.Parse([new(road.ForwardNode.Uid,0,0)],Now);
        using var source=new RoadPathSource(map);
        Assert.Empty(source.GetRouteComponents(route, 0));Assert.Null(source.GetRouteEntry(route,0));
    }

}
