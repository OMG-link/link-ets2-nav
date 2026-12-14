using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
// Exercises the production runtime with constructed inputs. Recorded SDK route snapshots are checked separately.
public sealed partial class WrapperRoundaboutProgressTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void MapPublicationCompletesTheRingBeforeCreatingAnyRingSpeech()
    {
        var now=DateTimeOffset.UnixEpoch;
        var map=new TruckLib.ScsMap.Map();
        var approach=Road.Add(map,Vector3.Zero,new(100,0,0),default);
        var exit=Road.Add(map,new(220,0,0),new(600,0,0),default);
        ulong entrance=approach.ForwardNode.Uid, selected=exit.Node.Uid;
        var internalNode=map.AddNode(new(160,0,0),true);
        const ulong firstExit=73;
        var ring=new RoundaboutStructure("waiting-ring",[1],[],[],1,[])
        {
            RingLength=150,InternalNodes=new HashSet<ulong>{internalNode.Uid},
            EntryPorts=[new(entrance,new(100,0,0)){Bearing=0}],
            ExitPorts=[new(firstExit,new(133,0,0)){Bearing=.45,DepartureBranches=[new(new(1,6),new(133,0,0))]},
                new(selected,new(220,0,0)){Bearing=1.2,DepartureBranches=[new(new(1,7),new(205,0,0))]}]
        };
        var first=new RouteEdge("prefab:1:0:1",entrance,internalNode.Uid,[new(100,0,0),new(160,0,0)]);
        var second=new RouteEdge("prefab:1:1:2",internalNode.Uid,selected,[new(160,0,0),new(205,0,0),new(220,0,0)])
            {NativeCurveSpans=[new(7,1)]};
        var sdk=RouteSnapshot.Parse([new(approach.Node.Uid,600,60),new(entrance,500,50),new(internalNode.Uid,440,44),
            new(selected,380,38),new(exit.ForwardNode.Uid,0,0)],now);
        var retries=new ObservedMapRetries();
        NearbyMapSnapshot Publish(bool ready)
        {
            var snapshot=new TruckLib.ScsMap.Map();
            foreach(var node in map.Nodes.Where(pair=>ready||pair.Key!=selected))snapshot.Nodes.Add(node.Key,node.Value);
            snapshot.MapItems.Add(approach.Uid,approach);
            if(ready)snapshot.MapItems.Add(exit.Uid,exit);
            var window=new NearbyMapSnapshot(snapshot,[],[],[])
                {RoadStructures=new Dictionary<ulong,RoundaboutStructure>{{1,ring}},PrefabPaths=ready?[first,second]:[first],Retries=retries};
            retries.Owner.Adopt(window,ready?2:1);
            return window;
        }
        var guidance=new GuidanceCoordinator();
        using var runtime=new NavigationRuntime(guidance:guidance);
        var queued=new List<QueuedGuidanceSpeech>();
        guidance.Queued+=queued.Add;
        NavigationDiagnostic Tick(NearbyMapSnapshot window,double x)
        {
            var frame=new GameDataSnapshot(new(x,0,0,.75,10,600-x,true,false,1,now),sdk,RouteAvailability.Available,"ring",true)
                {NavigationRoute=NavigationRouteState.Empty.Accept(sdk)};
            guidance.Observe(frame,now,processJourney:false);
            var status=runtime.ProcessFrame(frame,window,now).Navigation!;
            guidance.Tick(frame,now);
            return status;
        }
        GuidanceSourcePlan Plan()=>Assert.Single(guidance.Timeline.Sources,source=>source.Source=="navigation");

        Assert.Empty(Tick(Publish(false),30).Upcoming);
        Assert.Equal(100,Plan().NavigationResumeAlong!.Value,3);
        Assert.Empty(Plan().ActionPlanning);
        Assert.Empty(Plan().Sequences);
        Assert.Empty(guidance.Scheduler.PreparationPoints(guidance.Timeline,now));
        Assert.Empty(queued);
        Assert.Contains(new MapObjectKey(MapObjectKind.Node,selected),Assert.Single(retries.RouteReads).Missing);

        var completed=Publish(true);
        var result=Tick(completed,40);
        Assert.Contains(result.Upcoming,action=>action.Kind==ManeuverKind.EnterRoundabout);
        var series=Assert.Single(Plan().Sequences,sequence=>sequence.Id.StartsWith("roundabout:",StringComparison.Ordinal));
        Assert.Equal(3,series.Events.Count);
        Assert.Contains(series.Triggers,trigger=>trigger.Text.Contains("第二出口"));
        Tick(completed,82);
        Assert.Contains(queued,item=>item.SequenceId==series.Id&&item.Text.Contains("第二出口"));
        Assert.Single(Plan().Sequences,sequence=>sequence.Id.StartsWith("roundabout:",StringComparison.Ordinal));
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
        runtime.ProcessFrame(Data(90),original,now);
        // The new SDK route snapshot starts at the ring entrance. The new map window omits the approach road.
        var window=new TruckLib.ScsMap.Map();window.MapItems.Add(after.Uid,after);
        window.Nodes.Add(after.Node.Uid,after.Node);window.Nodes.Add(after.ForwardNode.Uid,after.ForwardNode);
        var smaller=new NearbyMapSnapshot(window,[],[],[]){PrefabPaths=[passage],RoadStructures=annotations,
            MissingConnection=_=>new MissingMapObjects([new(MapObjectKind.Item,999)],"test unloaded old prefix")};
        stable=stable.Accept(RouteSnapshot.Parse(full.Nodes.Skip(1),now));
        runtime.ProcessFrame(Data(100),smaller,now);runtime.ProcessFrame(Data(160),smaller,now);
        Assert.Single(logs,l=>l.StartsWith("Navigation instruction")&&l.Contains("\u8fdb\u5165\u73af\u5c9b"));
        Assert.Single(logs,l=>l.StartsWith("Navigation instruction")&&l.Contains("\u9a76\u51fa\u73af\u5c9b"));
        Assert.Same(full,stable.FullRoute);Assert.Equal(1,stable.CurrentNodeIndex);
    }


}
