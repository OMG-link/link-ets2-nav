using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group","Maneuvers")]
public sealed class OfficialBorderStationRouteTests
{
    [Theory]
    [InlineData("border-ruse",226.9,true)]
    [InlineData("border-roszke",200.56,false)]
    public void NativeBorderPassagesJoinAcrossTheirOrdinaryInterval(string fixture,double expectedGap,bool hasRoundabout)
    {
        string? game=Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_GAME");
        Assert.SkipWhen(string.IsNullOrEmpty(game),"Set LINK_ETS2_ROUTE_TEST_GAME to inspect the real map fixture.");
        using var archive=new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(game!));
        using var data=new GameDataManager(archive.FileSystem);
        data.Prepare(TestContext.Current.CancellationToken);
        using var stream=typeof(OfficialBorderStationRouteTests).Assembly.GetManifestResourceStream($"ReplayFixtures/{fixture}.json")!;
        using var input=JsonDocument.Parse(stream);
        var focal=input.RootElement.GetProperty("focal").EnumerateArray().Select(value=>value.GetSingle()).ToArray();
        var center=TruckLib.ScsMap.Map.GetSectorOfCoordinate(new Vector3(focal[0],focal[1],focal[2]));
        var sectors=from x in Enumerable.Range(center.X-1,3) from z in Enumerable.Range(center.Z-1,3) select new SectorCoordinate(x,z);
        var map=data.ReadWindow(sectors);
        var stations=BorderStationIndex.Build(data,map,TestContext.Current.CancellationToken).Inside;
        var prefabs=map.MapItems.Values.OfType<Prefab>().Where(prefab=>prefab.Nodes.All(node=>node is Node))
            .Select(prefab=>new PrefabPermissionSource(prefab,data.GetPrefabDescription(data.World.Prefabs[prefab.Model.ToString()].Descriptor))).ToArray();
        var access=PrefabPlayerAccessWindow.Build(prefabs,data.TrafficDefinitions,new GameMapData(map));
        var ringIndex=new RoundaboutMapIndex();
        foreach(var prefab in prefabs)
            ringIndex.AddPrefab(prefab.Prefab,access[prefab.Prefab.Uid],data.World.Prefabs[prefab.Prefab.Model.ToString()].Descriptor);
        foreach(var road in map.MapItems.Values.OfType<Road>())
            ringIndex.AddRoad(road,data.TrafficDefinitions);
        ringIndex.BuildNewSectors(map.Sectors.Keys);
        var owners=new List<ulong>();
        var edges=new List<RouteEdge>();
        foreach(var item in input.RootElement.GetProperty("passages").EnumerateArray())
        {
            ulong Uid(string key)=>Convert.ToUInt64(item.GetProperty(key).GetString(),16);
            ulong uid=Uid("Owner"),from=Uid("Start"),to=Uid("End");
            owners.Add(uid);
            if(map.MapItems[uid] is Road road)
            {
                edges.Add(data.GetRoadNavigation(road)!.Edge(road.Node.Uid==from));
                continue;
            }
            var prefab=(Prefab)map.MapItems[uid];
            var edge=PrefabPathGeometry.Build(prefab,access[uid].Descriptor).Single(path=>path.StartNodeUid==from&&path.EndNodeUid==to);
            int entry=item.GetProperty("EntrySlot").GetInt32(),exit=item.GetProperty("ExitSlot").GetInt32();
            var lane=edge.LanePaths.First(path=>path.EntryLane==entry&&path.ExitLane==exit);
            edges.Add(edge with{Points=lane.Points,SegmentStarts=lane.SegmentStarts});
        }
        var route=new RouteComponent(edges,edges.Select((_,i)=>(i,i+1)).ToList(),edges.Count+1);
        var starts=RouteGeometry.Stations(route);
        Assert.Contains(owners[0],stations);
        Assert.DoesNotContain(owners[1],stations);
        int nextEntry=owners.FindIndex(1,stations.Contains);
        Assert.InRange(nextEntry,2,edges.Count-1);
        Assert.InRange(starts[nextEntry]-starts[1],expectedGap-1,expectedGap+1);
        int exitVisit=owners.FindIndex(nextEntry,uid=>!stations.Contains(uid));
        int endVisit=exitVisit<0?edges.Count:exitVisit;
        var ring=RoundaboutRoutePlanner.Build(route,ringIndex.RoadAnnotations,route.SourceNodeIndices,
            uid=>map.Nodes.TryGetValue(uid,out var node)?node.Position:null);
        if(hasRoundabout)
        {
            Assert.Contains(ring.SelectMany(range=>range.Actions),action=>action.Kind==ManeuverKind.EnterRoundabout);
            Assert.Contains(ring.SelectMany(range=>range.Actions),action=>action.Kind==ManeuverKind.ExitRoundabout);
            Assert.All(ring,range=>
            {
                Assert.InRange(range.StartMeters,starts[1],starts[nextEntry]);
                Assert.InRange(range.EndMeters,starts[1],starts[nextEntry]);
            });
        }
        var routeNodes=edges.Select(edge=>edge.StartNodeUid).Append(edges[^1].EndNodeUid).ToArray();
        var sdk=RouteSnapshot.Parse(routeNodes.Select((node,i)=>new RouteNode(node,(routeNodes.Length-i-1)*50,10)),DateTimeOffset.UnixEpoch);
        var snapshot=new NearbyMapSnapshot(map,[],[],[])
        {
            PrefabPaths=edges,RoadStructures=ringIndex.RoadAnnotations,BorderStations=stations
        };
        using var paths=new RoadPathSource(snapshot);
        var plan=new NavigationStructurePlanner().Build(route,sdk,snapshot,paths,null,route.SourceNodeIndices,firstNodeOrdinal:1);
        var arrival=Assert.Single(plan.Actions,action=>action.Kind==ManeuverKind.ApproachBorderStation);
        Assert.Equal(starts[endVisit],arrival.EndDistanceMeters);
        Assert.Empty(plan.RoundaboutRanges);
        Assert.DoesNotContain(plan.Actions,a=>a.Kind is ManeuverKind.EnterRoundabout or ManeuverKind.ExitRoundabout);
        if(hasRoundabout)
        {
            Assert.InRange(exitVisit,nextEntry+1,edges.Count-1);
            Assert.Equal(0x609C5C3AA6130000ul,edges[exitVisit].StartNodeUid);
            Assert.True(plan.ActionConfirmedUntil>starts[exitVisit]);
            Assert.Contains(plan.Actions,a=>a.Kind==ManeuverKind.Destination&&a.DistanceMeters>starts[exitVisit]);
        }
    }
}
