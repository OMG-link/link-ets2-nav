using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
// Constructed production Runtime handoff; actual recorded SDK suffix evidence is checked separately.
public sealed partial class WrapperRoundaboutProgressTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "ManeuverPlayback")]
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public void TrimmingAndRollingTheSdkWindowNeverReplayTheRingSeries(int hostCut, bool appendTail)
    {
        var now=DateTimeOffset.UtcNow;var map=new TruckLib.ScsMap.Map();
        var before=Road.Add(map,Vector3.Zero,new(100,0,0),default);
        var after=Road.Add(map,new(200,0,0),new(400,0,0),default);
        ulong entry=before.ForwardNode.Uid,exit=after.Node.Uid;
        var passage=new RouteEdge("prefab:1:0:1",entry,exit,[new(100,0,0),new(180,0,0),new(200,0,0)]){NativeCurveSpans=[new(7,1)]};
        var ring=new RoundaboutStructure("same-ring",[1],[],[],1,[]){RingLength=100,
            EntryPorts=[new(entry,new(100,0,0)){Bearing=0}],
            ExitPorts=[new(exit,new(200,0,0)){Bearing=1,DepartureBranches=[new(new(1,7),new(180,0,0))]}]};
        var nearby=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=[passage],RoadStructures=new Dictionary<ulong,RoundaboutStructure>{{1,ring}}};
        RouteNode[] host=[new(before.Node.Uid,400,40),new(entry,300,30),new(entry,300,30),new(exit,200,20),new(after.ForwardNode.Uid,0,0)];
        var full=RouteSnapshot.Parse(appendTail ? host[..^1] : host,now);
        var stable=NavigationRouteState.Empty.Accept(full);var logs=new List<string>();var runtime=new NavigationRuntime(log:logs.Add);
        GameDataSnapshot Data(double x)=>new(new(x,0,0,.75,10,400,true,false,1,now),stable.CurrentSnapshot,RouteAvailability.Available,"same-session",true){NavigationRoute=stable};
        var first=runtime.Process(Data(90),nearby,now);int structures=runtime.StructureBuildCount,plans=runtime.EventPlanBuildCount;
        stable=stable.Accept(RouteSnapshot.Parse(host.Skip(hostCut),now));
        // At the shared endpoint both the trimmed approach and the ring lane fit the vehicle.
        var publishedMap=new TruckLib.ScsMap.Map();
        foreach(var node in map.Nodes)publishedMap.Nodes.Add(node.Key,node.Value);
        foreach(var item in map.MapItems)publishedMap.MapItems.Add(item.Key,item.Value);
        Road.Add(publishedMap,new(1000,0,1000),new(1100,0,1000),default);
        var published=nearby with{Map=publishedMap,PrefabPaths=[passage with{Points=passage.Points.ToArray()}]};
        var same=runtime.Process(Data(appendTail ? 110 : 90),published,now);
        if(!appendTail)Assert.Empty(runtime.CheckedSdkPassages);
        Assert.Equal(1,stable.FirstNodeOrdinal + stable.CurrentNodeIndex);
        if (appendTail)
        {
            Assert.True(runtime.StructureBuildCount > structures);
            Assert.Equal([1],runtime.CheckedSdkPassages);
            Assert.NotNull(same.ReferenceLanes);
            var originalExit = Assert.Single(first.Upcoming, a => a.Kind == ManeuverKind.ExitRoundabout);
            Assert.Equal(originalExit.Id, Assert.Single(same.Upcoming, a => a.HasSdkVisitIdentity).Id);
        }
        else
        {
            Assert.Same(full,stable.FullRoute);
            Assert.Equal(structures,runtime.StructureBuildCount);Assert.Equal(plans,runtime.EventPlanBuildCount);
            Assert.Equal(first.Upcoming.Select(a=>a.Id),same.Upcoming.Select(a=>a.Id));
        }
        runtime.Process(Data(160),nearby,now);
        Assert.Single(logs.Where(l=>l.StartsWith("Navigation instruction")&&l.Contains("\u8fdb\u5165\u73af\u5c9b")));
        Assert.Single(logs.Where(l=>l.StartsWith("Navigation instruction")&&l.Contains("\u9a76\u51fa\u73af\u5c9b")));
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void UnloadedMapPrefixKeepsTheSameSeriesInTheProductionRuntime()
    {
        var now=DateTimeOffset.UtcNow;var map=new TruckLib.ScsMap.Map();
        var before=Road.Add(map,Vector3.Zero,new(100,0,0),default);
        var after=Road.Add(map,new(200,0,0),new(400,0,0),default);
        ulong entry=before.ForwardNode.Uid,exit=after.Node.Uid;
        var passage=new RouteEdge("prefab:1:0:1",entry,exit,[new(100,0,0),new(180,0,0),new(200,0,0)]){NativeCurveSpans=[new(7,1)]};
        var ring=new RoundaboutStructure("same-ring",[1],[],[],1,[]){RingLength=100,
            EntryPorts=[new(entry,new(100,0,0)){Bearing=0}],
            ExitPorts=[new(exit,new(200,0,0)){Bearing=1,DepartureBranches=[new(new(1,7),new(180,0,0))]}]};
        var annotations=new Dictionary<ulong,RoundaboutStructure>{{1,ring}};
        var full=RouteSnapshot.Parse([new(before.Node.Uid,400,40),new(entry,300,30),new(exit,200,20),new(after.ForwardNode.Uid,0,0)],now);
        var stable=NavigationRouteState.Empty.Accept(full);var logs=new List<string>();var runtime=new NavigationRuntime(log:logs.Add);
        GameDataSnapshot Data(double x)=>new(new(x,0,0,.75,10,400,true,false,1,now),stable.CurrentSnapshot,RouteAvailability.Available,"same-session",true){NavigationRoute=stable};
        var original=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=[passage],RoadStructures=annotations};
        runtime.Process(Data(90),original,now);
        // The SDK dropped its driven prefix and the active window contains only the ring and tail.
        var window=new TruckLib.ScsMap.Map();window.MapItems.Add(after.Uid,after);
        window.Nodes.Add(after.Node.Uid,after.Node);window.Nodes.Add(after.ForwardNode.Uid,after.ForwardNode);
        var smaller=new NearbyMapSnapshot(window,[],[],[]){PrefabPaths=[passage],RoadStructures=annotations,
            MissingConnection=_=>new MissingMapObjects([new(MapObjectKind.Item,999)],"test unloaded old prefix")};
        stable=stable.Accept(RouteSnapshot.Parse(full.Nodes.Skip(1),now));
        runtime.Process(Data(100),smaller,now);runtime.Process(Data(160),smaller,now);
        Assert.Single(logs,l=>l.StartsWith("Navigation instruction")&&l.Contains("\u8fdb\u5165\u73af\u5c9b"));
        Assert.Single(logs,l=>l.StartsWith("Navigation instruction")&&l.Contains("\u9a76\u51fa\u73af\u5c9b"));
        Assert.Same(full,stable.FullRoute);Assert.Equal(1,stable.CurrentNodeIndex);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void RuntimeQueuesBothRingVisitsAsSdkConsumptionMovesTheProgressBound()
    {
        var now=DateTimeOffset.UtcNow;var logs=new List<string>();
        var pass=new RouteEdge("prefab:1:0:1",10,12,[Vector3.Zero,new(80,0,0),new(100,0,0)]){NativeCurveSpans=[new(7,1)]};
        var back=new RouteEdge("prefab:2:0:1",12,10,[new(100,0,0),Vector3.Zero]);
        var ring=new RoundaboutStructure("same-ring",[1],[],[],1,[]){RingLength=100,
            EntryPorts=[new(10,Vector3.Zero){Bearing=0}],
            ExitPorts=[new(12,new(100,0,0)){Bearing=1,DepartureBranches=[new(new(1,7),new(80,0,0))]}]};
        var nearby=new NearbyMapSnapshot(new TruckLib.ScsMap.Map(),[],[],[]){PrefabPaths=[pass,back],
            RoadStructures=new Dictionary<ulong,RoundaboutStructure>{{1,ring}}};
        var full=RouteSnapshot.Parse([new(10,300,30),new(12,200,20),new(10,100,10),new(12,0,0)],now);
        var stable=NavigationRouteState.Empty.Accept(full);var runtime=new NavigationRuntime(log:logs.Add);
        GameDataSnapshot Data(double x)=>new(new(x,0,0,.75,10,300,true,false,1,now),stable.CurrentSnapshot,
            RouteAvailability.Available,"same-session",true){NavigationRoute=stable};
        Assert.NotNull(runtime.Process(Data(0),nearby,now).ReferenceLanes);
        runtime.Process(Data(60),nearby,now);
        var ids=runtime.ReferenceProjection!.PassageIds.ToArray();
        double along=runtime.ReferenceProjection.Along;
        var publishedMap=new TruckLib.ScsMap.Map();
        Road.Add(publishedMap,new(1000,0,1000),new(1100,0,1000),default);
        nearby=nearby with{Map=publishedMap,PrefabPaths=[pass with{Points=pass.Points.ToArray()},back]};
        runtime.Process(Data(60),nearby,now);
        Assert.Equal(ids,runtime.ReferenceProjection!.PassageIds);
        Assert.Equal(along,runtime.ReferenceProjection.Along);
        Assert.Empty(runtime.CheckedSdkPassages);
        stable=stable.Accept(RouteSnapshot.Parse(full.Nodes.Skip(2).ToArray(),now));
        Assert.Equal(2,stable.CurrentNodeIndex);
        Assert.NotNull(runtime.Process(Data(0),nearby,now).ReferenceLanes);
        runtime.Process(Data(60),nearby,now);
        Assert.Equal(2,logs.Count(l=>l.StartsWith("Navigation instruction")&&l.Contains("\u8fdb\u5165\u73af\u5c9b")));
        Assert.Equal(2,logs.Count(l=>l.StartsWith("Navigation instruction")&&l.Contains("\u9a76\u51fa\u73af\u5c9b")));
    }
}
