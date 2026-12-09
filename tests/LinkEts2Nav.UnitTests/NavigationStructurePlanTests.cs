using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed class NavigationStructurePlanTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    private static (NearbyMapSnapshot Scene,RouteSnapshot Route) Scene()
    {
        var map=new TruckLib.ScsMap.Map();
        var incoming=Road.Add(map,new(0,0,0),new(0,0,700),default);
        var right=Road.Add(map,new(-30,0,730),new(-600,0,730),default);
        var straight=Road.Add(map,new(0,0,760),new(0,0,1300),default);
        RouteEdge[] links=[new("prefab:ABC:0:1",incoming.ForwardNode.Uid,right.Node.Uid,
            [new(0,0,700),new(0,0,710),new(-10,0,725),new(-30,0,730)])
            {Junction=new(2,2,1),NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=-Vector3.UnitX},
            new("prefab:ABC:0:2",incoming.ForwardNode.Uid,straight.Node.Uid,[new(0,0,700),new(0,0,760)])
            {Junction=new(2,2,1),NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=Vector3.UnitZ}];
        var route=RouteSnapshot.Parse([new(incoming.Node.Uid,1300,60),new(incoming.ForwardNode.Uid,600,30),
            new(right.Node.Uid,570,28),new(right.ForwardNode.Uid,0,0)],Now);
        return (new(map,[],[],[]){PrefabPaths=links},route);
    }
    private static GameDataSnapshot Data(RouteSnapshot route,float z,DateTimeOffset now)
        =>new(new(0,0,z,.5,15,1000,true,false,100,now),route,RouteAvailability.Available,"session",true){NavigationRoute=NavigationRouteState.Empty.Accept(route)};

    [Fact]
    public void PublishedTailWaitsForTheExactMissingBridgeBeforePlanningMoreActions()
    {
        var native=new TruckLib.ScsMap.Map();
        var a=Road.Add(native,new(0,0,-100),Vector3.Zero,default).ForwardNode;
        var bridge=Road.Add(native,new(40,0,40),new(160,0,40),default);
        var d=Road.Add(native,new(200,0,90),new(200,0,180),default).Node;
        var route=RouteSnapshot.Parse([new(a.Uid,300,30),new(bridge.Node.Uid,240,24),
            new(bridge.ForwardNode.Uid,100,10),new(d.Uid,0,0)],Now);
        RouteEdge Fork(string id,ulong entry,ulong exit,Vector3[] points,Vector3 forward,Vector3 turn)
            =>new(id,entry,exit,points)
                {Junction=new(2,2,1),NativeEntryTangent=forward,NativeExitTangent=turn};
        RouteEdge[] first=[
            Fork("prefab:A1:0:1",a.Uid,bridge.Node.Uid,[Vector3.Zero,new(0,0,25),new(40,0,40)],Vector3.UnitZ,Vector3.UnitX),
            Fork("prefab:A1:0:2",a.Uid,900,[Vector3.Zero,new(0,0,80)],Vector3.UnitZ,Vector3.UnitZ)];
        RouteEdge[] later=[
            Fork("prefab:A2:0:1",bridge.ForwardNode.Uid,d.Uid,[new(160,0,40),new(190,0,40),new(200,0,90)],Vector3.UnitX,Vector3.UnitZ),
            Fork("prefab:A2:0:2",bridge.ForwardNode.Uid,901,[new(160,0,40),new(240,0,40)],Vector3.UnitX,Vector3.UnitX)];
        var retries=new ObservedMapRetries();
        NearbyMapSnapshot Publish(long revision,bool tail,bool joined)
        {
            var map=new TruckLib.ScsMap.Map();
            foreach(var uid in new[]{a.Uid,bridge.Node.Uid,bridge.ForwardNode.Uid,d.Uid})map.Nodes.Add(uid,native.Nodes[uid]);
            if(joined)map.MapItems.Add(bridge.Uid,bridge);
            var scene=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=tail?[..first,..later]:first,Retries=retries};
            retries.Owner.Adopt(scene,revision);
            return scene;
        }

        var guidance=new GuidanceCoordinator();
        using var runtime=new NavigationRuntime(guidance:guidance);
        var queued=new List<QueuedGuidanceSpeech>();
        guidance.Queued+=queued.Add;
        void Tick(NearbyMapSnapshot scene,float z,float x=0,double heading=.5)
        {
            var frame=Data(route,z,Now) with{Vehicle=new(x,0,z,heading,10,300,true,false,1,Now)};
            guidance.Observe(frame,Now,processJourney:false);
            runtime.ProcessFrame(frame,scene,Now);
            guidance.Tick(frame,Now);
        }

        Tick(Publish(1,false,false),0);
        Assert.Equal([new MapObjectKey(MapObjectKind.Item,bridge.Uid)],Assert.Single(retries.RouteReads).Missing);
        Assert.Empty(queued);
        var pendingAction=Assert.Single(guidance.Timeline.Sources.Single(s=>s.Source=="navigation").ActionPlanning);
        Assert.Equal(NavigationBriefingReason.WaitingForCombination,pendingAction.Reason);
        Tick(Publish(2,true,false),7);
        Assert.All(retries.RouteReads,read=>Assert.Equal([new MapObjectKey(MapObjectKind.Item,bridge.Uid)],read.Missing));
        Assert.All(guidance.Timeline.Sources.SelectMany(s=>s.Events),entry=>
            Assert.False(entry.Id.StartsWith("prefab:A2:",StringComparison.Ordinal)||entry.Id.StartsWith("destination:")));
        Assert.DoesNotContain(guidance.Timeline.Sources.SelectMany(s=>s.Triggers),trigger=>trigger.Text.Contains(NavigationPrompts.Action(ManeuverKind.Destination)));
        Assert.DoesNotContain(retries.RouteReads,read=>read.Revision==2&&read.Missing.Count==0);
        int before=retries.RouteReads.Count;
        var joined=Publish(3,true,true);
        Assert.Contains(retries.RouteReads.Skip(before),read=>read.Revision==3&&read.Missing.Count==0);
        Tick(joined,9);
        var actions=Assert.Single(guidance.Timeline.Sources,s=>s.Source=="navigation").ActionPlanning;
        Assert.Contains(actions,action=>action.EventId.StartsWith("prefab:A2:",StringComparison.Ordinal));
        Assert.Contains(actions,action=>action.Kind==ManeuverKind.Destination);
        Assert.Contains(queued,item=>item.EventId.StartsWith("prefab:A1:",StringComparison.Ordinal));
        Assert.DoesNotContain(queued,item=>item.EventId.StartsWith("destination:"));
        Tick(joined,40,100,.75);
        Assert.Contains(queued,item=>item.EventId.StartsWith("prefab:A2:",StringComparison.Ordinal));
        Tick(joined,77,197);
        Assert.Contains(queued,item=>item.EventId.StartsWith("prefab:A2:",StringComparison.Ordinal)
            &&item.Stage==nameof(SpeechTriggerKind.Execution) && item.Text.Contains(NavigationPrompts.Action(ManeuverKind.Destination)));
    }

    [Fact]
    public void PublishedLongPrefabPassageCannotSkipTheMissingMiddleSdkNode()
    {
        var native=new TruckLib.ScsMap.Map();
        var road=Road.Add(native,Vector3.Zero,new(0,0,100),default);
        var a=road.Node;
        var b=road.ForwardNode;
        var c=Road.Add(native,new(0,0,220),new(0,0,330),default).Node;
        var route=RouteSnapshot.Parse([new(a.Uid,220,22),new(b.Uid,120,12),new(c.Uid,0,0)],Now);
        RouteEdge Link(string id,INode from,INode to)=>new(id,from.Uid,to.Uid,[from.Position,to.Position]);
        var direct=Link("prefab:AC:0:2",a,c);
        var first=Link("prefab:AB:0:1",a,b);
        var second=Link("prefab:BC:1:2",b,c);
        var retries=new ObservedMapRetries();
        NearbyMapSnapshot Publish(long revision,bool ready)
        {
            var map=new TruckLib.ScsMap.Map();
            map.Nodes.Add(a.Uid,a);
            map.Nodes.Add(c.Uid,c);
            if(ready)map.Nodes.Add(b.Uid,b);
            var scene=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=ready?[direct,first,second]:[direct],Retries=retries};
            retries.Owner.Adopt(scene,revision);
            return scene;
        }
        using var runtime=new NavigationRuntime();
        var initial=runtime.Process(Data(route,0,Now),Publish(1,false),Now);
        Assert.Empty(initial.Upcoming);
        Assert.Equal([new MapObjectKey(MapObjectKind.Node,b.Uid)],Assert.Single(retries.RouteReads).Missing);
        var ready=Publish(2,true);
        Assert.Contains(retries.RouteReads,read=>read.Revision==2&&read.Missing.Count==0);
        using var source=new RoadPathSource(ready.Map,ready.PrefabPaths,confirmInOrder:true);
        var component=Assert.Single(source.GetRouteComponents(route));
        Assert.Equal([first.Id,second.Id],component.Select(edge=>edge.Id));
        Assert.Equal([(0,1),(1,2)],component.SourceNodeRanges);
        var arrival=Assert.Single(runtime.Process(Data(route,0,Now),ready,Now).Upcoming,
            action=>action.Kind==ManeuverKind.Destination);
        Assert.Equal(220,arrival.DistanceMeters,2);
    }

    [Fact]
    public void MovementAndSdkObjectRefreshOnlyAdvanceExistingPlans()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        var native=new NativeLaneGraph(new RoadPathSource(scene.Scene.Map,scene.Scene.PrefabPaths).GetNavigationGraph());
        var auxiliaries=AuxiliaryLaneIndex.Build(native,TestContext.Current.CancellationToken);
        scene=(scene.Scene with{AuxiliaryLanes=auxiliaries},scene.Route);
        var reused=new RoadPathSource(scene.Scene.Map,scene.Scene.PrefabPaths,native:native);
        Assert.Same(native.Edges,reused.GetNavigationGraph());
        var routed=reused.GetRouteComponents(scene.Route)[0];
        Assert.Contains(native.Edges,e=>ReferenceEquals(e,routed[0]));
        runtime.Process(Data(scene.Route,10,Now),scene.Scene,Now);
        var original=coordinator.Timeline.Sources.Single(p=>p.Source=="navigation").Sequences;
        for(int i=1;i<30;i++)
        {
            var now=Now.AddMilliseconds(i*200);
            var route=scene.Route with{ReceivedAt=now,Revision="irrelevant test revision "+i,
                Nodes=scene.Route.Nodes.Select(n=>n with{DistanceToEndMeters=n.DistanceToEndMeters*2,TimeToEndSeconds=n.TimeToEndSeconds+3}).ToArray()};
            var data=Data(route,10+i*3,now);
            // A new wrapper and new equivalent annotation dictionary are not map changes.
            runtime.Process(data,scene.Scene with{RoadStructures=new Dictionary<ulong,RoundaboutStructure>()},now);
            coordinator.Tick(data,now);
            var current=coordinator.Timeline.Sources.Single(p=>p.Source=="navigation");
            Assert.Same(original,current.Sequences);Assert.Equal(now,current.ObservedAt);
        }
        Assert.Equal(1,runtime.StructureBuildCount);Assert.Equal(1,runtime.EventPlanBuildCount);
    }

    [Fact]
    public void MapGeometryCompletionAndTrueRouteMeaningRebuildTheStructure()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        var partial=scene.Scene with{PrefabPaths=[]};
        runtime.Process(Data(scene.Route,10,Now),partial,Now);
        Assert.Equal(1,runtime.StructureBuildCount);
        runtime.Process(Data(scene.Route,20,Now),scene.Scene,Now);
        Assert.Equal(2,runtime.StructureBuildCount);
        Assert.NotNull(runtime.Process(Data(scene.Route,30,Now),scene.Scene,Now).Next);
        Assert.Equal(2,runtime.StructureBuildCount);
        runtime.Process(Data(scene.Route with{MayBeTruncated=true},40,Now),scene.Scene,Now);
        Assert.Equal(3,runtime.StructureBuildCount);
    }

    [Fact]
    public void PassingRoadAndPrefabBoundariesDoesNotRebuildTheGraphOrEventTable()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        var poses=new[]{(0f,600f,.5),(0f,695f,.5),(-30f,730f,.25),(-100f,730f,.25),(-300f,730f,.25)};
        IReadOnlyList<SpeechSequence>? sequences=null;
        for(int i=0;i<poses.Length;i++)
        {
            var (x,z,heading)=poses[i];var now=Now.AddMilliseconds(i*200);
            var data=Data(scene.Route,z,now) with{Vehicle=new(x,0,z,heading,15,1000,true,false,100,now)};
            runtime.Process(data,scene.Scene,now);coordinator.Tick(data,now);
            var current=coordinator.Timeline.Sources.Single(p=>p.Source=="navigation").Sequences;
            sequences??=current;Assert.Same(sequences,current);
        }
        Assert.Equal(1,runtime.StructureBuildCount);Assert.Equal(1,runtime.EventPlanBuildCount);
    }

    [Fact]
    public void ReadOnlyAnalysisAlsoPlansOnceInsteadOfReenteringTheLegacyPolicyOnEachPosition()
    {
        var scene=Scene();var runtime=new NavigationRuntime();
        for(int i=0;i<25;i++)
        {
            var now=Now.AddMilliseconds(i*200);
            runtime.Process(Data(scene.Route,20+i*10,now),scene.Scene,now);
        }
        Assert.Equal(1,runtime.StructureBuildCount);Assert.Equal(1,runtime.EventPlanBuildCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RouteReplacementWithdrawsTheSameFutureTurnInBothDrivers(bool hostDrives, bool explicitObservation)
    {
        var scene = Scene();
        var host = hostDrives ? new GuidanceCoordinator() : null;
        var runtime = new NavigationRuntime(guidance: host);
        var guidance = runtime.Coordinator;
        var queued = new List<QueuedGuidanceSpeech>();
        guidance.Queued += queued.Add;
        var stable = NavigationRouteState.Empty.Accept(scene.Route);
        void Step(float z)
        {
            var data = Data(stable.CurrentSnapshot, z, Now) with { NavigationRoute = stable };
            if (explicitObservation) host!.Observe(data, Now);
            int before = queued.Count;
            runtime.Process(data, scene.Scene, Now);
            if (host is null) return;
            Assert.Equal(before, queued.Count);
            host.Tick(data, Now);
        }

        Step(250);
        var old = Assert.Single(queued, q => q.Source == "navigation");
        Assert.Contains("右转", old.Text);
        Assert.True(guidance.Scheduler.IsConsumed(old.Source, old.TriggerId));
        var straight = scene.Scene.Map.MapItems.Values.OfType<Road>().Single(r => r.Node.Position.Z == 760);
        stable = stable.Accept(RouteSnapshot.Parse([scene.Route.Nodes[0], scene.Route.Nodes[1],
            new(straight.Node.Uid, 500, 20), new(straight.ForwardNode.Uid, 0, 0)], Now));
        queued.Clear();
        Step(600);
        Step(680);
        var current = Assert.Single(guidance.Timeline.Sources, p => p.Source == "navigation");
        Assert.DoesNotContain(current.Events, e => e.Id == old.EventId);
        Assert.False(guidance.Scheduler.IsConsumed(old.Source, old.TriggerId));
        Assert.DoesNotContain(queued, q => q.Text.Contains("右转"));
        Assert.Equal(2, runtime.StructureBuildCount);
        Assert.Equal(2, runtime.EventPlanBuildCount);
    }

    [Fact]
    public void RoadPathComponentsSurvivePositionAndDistanceRefreshButNotTopologyChanges()
    {
        var scene=Scene();var source=new RoadPathSource(scene.Scene.Map,scene.Scene.PrefabPaths);
        var before=source.GetRouteComponents(scene.Route);
        var changedDistances=scene.Route with{Nodes=scene.Route.Nodes.Select(n=>n with{DistanceToEndMeters=n.DistanceToEndMeters*2}).ToArray()};
        Assert.Same(before,source.GetRouteComponents(changedDistances));
        Assert.Same(before[0],source.GetPath(new(0,0,25),Vector3.UnitZ,changedDistances,RouteAvailability.Available));
        Assert.Equal(1,source.RouteStructureBuildCount);
        var trimmed=scene.Route with{Nodes=scene.Route.Nodes.Skip(1).ToArray()};
        Assert.NotSame(before,source.GetRouteComponents(trimmed));Assert.Equal(2,source.RouteStructureBuildCount);
    }

    [Fact]
    public void TailContinuationIsPlannedBeforeTheLastActionHasFinished()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        NavigationManeuver action=new("turn",ManeuverKind.TurnLeft,300,"in","out"){EndDistanceMeters=340};
        var plan=planner.Build("session","route",Now,0,[action],true,false,true,scheduler,"frame",confirmedContinuationEndAlong:2000);
        var tail=Assert.Single(plan.Sequences,s=>s.Id.StartsWith("continuation:"));
        Assert.Equal(340,Assert.Single(tail.Triggers).AlongMeters);
        timeline.Publish(plan);scheduler.Update(timeline,Now,10);
        timeline.UpdateProgress("navigation","session",341,Now.AddSeconds(1),true);
        Assert.Contains(scheduler.Update(timeline,Now.AddSeconds(1),10),r=>r.Trigger.Text==NavigationPrompts.Continue()&&r.Disposition==TriggerDisposition.Queued);
    }

    [Fact]
    public void ExplicitSegmentBreakPreservesMileageAndPositionProjection()
    {
        RouteEdge collapsed=new("ring",1,3,[new(0,0,0),new(0,0,10),new(0,0,15),new(0,0,25)]){SegmentStarts=[2]};
        Assert.Equal(20,RouteGeometry.Length(collapsed));
        Assert.Equal(15,new DirectedPathMatcher().ProjectDistance(new(0,0,20),Vector3.UnitZ,[collapsed]));
    }

    [Fact]
    public void StructureRefinementReanchorsTheExecutionWindowWithoutRepeatingConsumedPreviews()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        NavigationManeuver M(double distance)=>new("turn",ManeuverKind.TurnLeft,distance,"in","out"){EndDistanceMeters=distance+38.879315};
        timeline.Publish(planner.Build("session","route",Now,0,[M(1000)],true,false,false,scheduler,"frame"));
        scheduler.Update(timeline,Now,10); // The initial overview is already consumed.
        const double distance=26.026826753338355,drift=60.58180618286133;
        double player=1000-drift-distance;
        var refined=planner.Build("session","route",Now,player,[M(distance)],true,false,false,scheduler,"frame");
        timeline.Publish(refined);
        Assert.Equal(player+distance,Assert.Single(refined.Events).AlongMeters,6);
        Assert.Equal(player+distance+38.879315,Assert.Single(refined.Sequences).EndAlongMeters!.Value,6);
        var due=scheduler.Update(timeline,Now,13.75);
        Assert.Contains(due,r=>r.Trigger.Kind==SpeechTriggerKind.Execution&&r.Disposition==TriggerDisposition.Queued);
        Assert.DoesNotContain(due,r=>r.Trigger.Kind==SpeechTriggerKind.Overview);
    }

    [Fact]
    public void RepeatedPhysicalJunctionsRetainIndependentVisitSeriesAcrossPrefixTrimming()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();
        NavigationManeuver M(double distance)=>new("same-junction",ManeuverKind.TurnLeft,distance,"in","out"){EndDistanceMeters=distance+30};
        var initial=planner.Build("session","route",Now,0,[M(100),M(500)],true,false,false,scheduler,"frame");
        Assert.Equal(2,initial.Sequences.Count);
        var second=initial.Events.MaxBy(e=>e.AlongMeters)!;
        var trimmed=planner.Build("session","trimmed",Now,200,[M(300)],true,false,false,scheduler,"frame");
        Assert.Contains(trimmed.Events,e=>e.Id==second.Id&&e.AlongMeters==500);
    }

    [Fact]
    public void RefinedPredecessorEndAlsoReanchorsTheFollowingFirstPreview()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();
        NavigationManeuver M(string id,double along)=>new(id,ManeuverKind.TurnLeft,along,"in","out"){EndDistanceMeters=along+40};
        planner.Build("session","route",Now,0,[M("first",1000),M("second",2000)],true,false,false,scheduler,"frame");
        var refined=planner.Build("session","route",Now,900,[M("first",40),M("second",1040)],true,false,false,scheduler,"frame");
        var second=Assert.Single(refined.Triggers,t=>t.Id.StartsWith("second")&&t.Kind==SpeechTriggerKind.Overview);
        Assert.Equal(980,second.AlongMeters);
    }
    private sealed class SilentPlayer:IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file,CancellationToken token)=>Task.CompletedTask;
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UnlocatedVehicleKeepsPendingSpeechUntilASdkRouteReplacementIsConfirmed(bool replan, bool alreadyPlayed)
    {
        var scene=Scene();var stable=NavigationRouteState.Empty.Accept(scene.Route);
        await using var playback=new GuidancePlaybackManager(null,new SilentPlayer(),()=>alreadyPlayed ? "test-audio" : null,cancellationToken:TestContext.Current.CancellationToken);
        var coordinator=new GuidanceCoordinator(playback:playback);var runtime=new NavigationRuntime(guidance:coordinator);
        var queued=new List<QueuedGuidanceSpeech>();coordinator.Queued+=queued.Add;
        var completed=new TaskCompletionSource<QueuedGuidanceSpeech>(TaskCreationOptions.RunContinuationsAsynchronously);
        playback.Played+=item=>completed.TrySetResult(item);
        void Step(bool located)
        {
            var data=Data(stable.CurrentSnapshot,250,Now) with{NavigationRoute=stable};
            if(!located)data=data with{Vehicle=data.Vehicle! with{X=3000}};
            coordinator.Observe(data,Now,processJourney:false);runtime.Process(data,scene.Scene,Now);coordinator.Tick(data,Now);
        }
        Step(true);var old=Assert.Single(queued,p=>p.Source=="navigation");
        if(alreadyPlayed)Assert.Equal(old,await completed.Task.WaitAsync(TimeSpan.FromSeconds(4),TestContext.Current.CancellationToken));
        else Assert.Contains(old,playback.Pending);
        if(replan)
        {
            var straight=scene.Scene.Map.MapItems.Values.OfType<Road>().Single(r=>r.Node.Position.Z==760);
            stable=stable.Accept(RouteSnapshot.Parse([scene.Route.Nodes[0],scene.Route.Nodes[1],new(straight.Node.Uid,500,20),new(straight.ForwardNode.Uid,0,0)],Now));
        }
        Step(false);
        Assert.DoesNotContain(coordinator.Timeline.Sources,p=>p.Source==old.Source&&p.Active);
        Assert.Equal(!alreadyPlayed && !replan,playback.Pending.Contains(old));
        Assert.Equal(!replan,coordinator.Scheduler.IsConsumed(old.Source,old.TriggerId));
        Step(true);
        Assert.Equal(!alreadyPlayed && !replan,playback.Pending.Contains(old));
    }
    [Fact]
    public void ClearingAndRestoringIdenticalSdkNodesRepublishesWithoutRebuildingGeometry()
    {
        var scene=Scene();var stable=NavigationRouteState.Empty.Accept(scene.Route);
        var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        void Step(bool cleared=false)
        {
            var data=Data(stable.CurrentSnapshot,250,Now) with{NavigationRoute=stable,RouteAvailability=stable.CurrentSnapshot.Availability};
            if(cleared)data=data with{Vehicle=data.Vehicle! with{NavigationDistanceRemainingMeters=0}};
            coordinator.Observe(data,Now);runtime.Process(data,scene.Scene,Now);coordinator.Tick(data,Now);
        }
        Step();int builds=runtime.StructureBuildCount,events=runtime.EventPlanBuildCount;
        stable=stable.Accept(RouteSnapshot.Parse([],Now));Step(true);
        Assert.DoesNotContain(coordinator.Timeline.Sources,p=>p.Source=="navigation");
        stable=stable.Accept(scene.Route);Step();
        Assert.Contains(coordinator.Timeline.Sources,p=>p.Source=="navigation");
        Assert.Equal(builds,runtime.StructureBuildCount);Assert.Equal(events+1,runtime.EventPlanBuildCount);
    }

}
