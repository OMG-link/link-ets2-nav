using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NavigationStructurePlanTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "ManeuverPlayback")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PublishedTailWaitsForTheExactMissingBridgeBeforePlanningMoreActions(bool publishFollowingAction)
    {
        var native=new TruckLib.ScsMap.Map();
        var upstream=Road.Add(native,new(0,0,-500),Vector3.Zero,default);
        var a=upstream.ForwardNode;
        var beginning=Road.Add(native,new(-130,0,-550),new(-60,0,-550),default).ForwardNode;
        var bridge=Road.Add(native,new(40,0,40),new(160,0,40),default);
        var d=Road.Add(native,new(200,0,90),new(200,0,180),default).Node;
        var route=RouteSnapshot.Parse([new(beginning.Uid,900,90),new(upstream.Node.Uid,800,80),new(a.Uid,300,30),new(bridge.Node.Uid,240,24),
            new(bridge.ForwardNode.Uid,100,10),new(d.Uid,0,0)],Now);
        RouteEdge Fork(string id,ulong entry,ulong exit,Vector3[] points,Vector3 forward,Vector3 turn)
            =>new(id,entry,exit,points)
                {Junction=new(2,2,1),NativeEntryTangent=forward,NativeExitTangent=turn};
        RouteEdge[] first=[
            Fork("prefab:A0:0:1",beginning.Uid,upstream.Node.Uid,
                [new(-60,0,-550),new(-15,0,-550),new(0,0,-500)],Vector3.UnitX,Vector3.UnitZ),
            Fork("prefab:A0:0:2",beginning.Uid,899,[new(-60,0,-550),new(30,0,-550)],Vector3.UnitX,Vector3.UnitX),
            Fork("prefab:A1:0:1",a.Uid,bridge.Node.Uid,[Vector3.Zero,new(0,0,25),new(40,0,40)],Vector3.UnitZ,Vector3.UnitX),
            Fork("prefab:A1:0:2",a.Uid,900,[Vector3.Zero,new(0,0,80)],Vector3.UnitZ,Vector3.UnitZ)];
        RouteEdge[] later=[
            Fork("prefab:A2:0:1",bridge.ForwardNode.Uid,d.Uid,[new(160,0,40),new(190,0,40),new(200,0,90)],Vector3.UnitX,Vector3.UnitZ),
            Fork("prefab:A2:0:2",bridge.ForwardNode.Uid,901,[new(160,0,40),new(240,0,40)],Vector3.UnitX,Vector3.UnitX)];
        var retries=new ObservedMapRetries();
        NearbyMapSnapshot Publish(long revision,bool tail,bool joined,bool unrelated=false,bool changed=false)
        {
            var map=new TruckLib.ScsMap.Map();
            foreach(var uid in new[]{beginning.Uid,upstream.Node.Uid,a.Uid,bridge.Node.Uid,bridge.ForwardNode.Uid,d.Uid})
                map.Nodes.Add(uid,native.Nodes[uid]);
            map.MapItems.Add(upstream.Uid,upstream);
            if(joined)map.MapItems.Add(bridge.Uid,bridge);
            if(unrelated)Road.Add(map,new(1000,0,1000),new(1100,0,1000),default);
            // Recreate the lists to exercise value-equivalent publication.
            var prefix=first.Select(edge=>edge with{Points=edge.Points.ToArray()}).ToArray();
            var suffix=changed?[later[0] with{Points=[new(160,0,40),new(185,0,44),new(200,0,90)]},later[1]]:later;
            var scene=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=tail?[..prefix,..suffix]:prefix,Retries=retries};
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

        GuidanceSourcePlan Plan()=>Assert.Single(guidance.Timeline.Sources,s=>s.Source=="navigation");
        Tick(Publish(1,false,false),-550,-60,.75);
        Assert.Equal([0,1,2,3],runtime.CheckedSdkPassages);
        Assert.Equal([0,1,2],runtime.RebuiltManeuverVisits);
        Assert.Equal([0,1,2],runtime.RebuiltReferenceVisits);
        var finalized=Assert.Single(Plan().Sequences,sequence=>sequence.Id.StartsWith("prefab:A0:",StringComparison.Ordinal));
        int referenceBuilds=runtime.ReferenceBuildCount;
        int planBuilds=runtime.EventPlanBuildCount;
        Assert.Equal([new MapObjectKey(MapObjectKind.Item,bridge.Uid)],Assert.Single(retries.RouteReads).Missing);
        var spoken=Assert.Single(queued,item=>item.EventId.StartsWith("prefab:A0:",StringComparison.Ordinal));
        Assert.DoesNotContain(Plan().ActionPlanning,action=>action.EventId.StartsWith("prefab:A1:",StringComparison.Ordinal));
        Assert.NotNull(Plan().NavigationResumeAlong);
        Assert.DoesNotContain(runtime.HandedOffSpeechActionIds,id=>id.StartsWith("prefab:A1:",StringComparison.Ordinal));
        foreach(var window in new[]{(Number:2,Tail:false,Unrelated:false),(Number:3,Tail:false,Unrelated:true),(Number:4,Tail:true,Unrelated:true)})
        {
            Tick(Publish(window.Number,window.Tail,false,window.Unrelated),-550,-60,.75);
            Assert.Empty(runtime.CheckedSdkPassages);
            Assert.Empty(runtime.RebuiltManeuverVisits);
            Assert.Empty(runtime.RebuiltReferenceVisits);
            Assert.Empty(runtime.RebuiltSpeechActionIds);
            Assert.Equal(referenceBuilds,runtime.ReferenceBuildCount);
            Assert.Equal(planBuilds,runtime.EventPlanBuildCount);
            Assert.Same(finalized,Assert.Single(Plan().Sequences,sequence=>sequence.Id==finalized.Id));
        }
        Assert.All(retries.RouteReads,read=>Assert.Equal([new MapObjectKey(MapObjectKind.Item,bridge.Uid)],read.Missing));
        Assert.All(guidance.Timeline.Sources.SelectMany(s=>s.Events),entry=>
            Assert.False(entry.Id.StartsWith("prefab:A2:",StringComparison.Ordinal)||entry.Id.StartsWith("destination:")));
        Assert.DoesNotContain(guidance.Timeline.Sources.SelectMany(s=>s.Triggers),trigger=>trigger.Text.Contains(NavigationPrompts.Action(ManeuverKind.Destination)));
        Assert.DoesNotContain(retries.RouteReads,read=>read.Revision==2&&read.Missing.Count==0);
        if(!publishFollowingAction)
        {
            var boundaryOnly=Publish(5,false,true);
            Tick(boundaryOnly,-550,-60,.75);
            Assert.Contains(2,runtime.RebuiltManeuverVisits);
            Assert.DoesNotContain(0,runtime.RebuiltManeuverVisits);
            Assert.Same(finalized,Assert.Single(Plan().Sequences,sequence=>sequence.Id==finalized.Id));
            Assert.Equal(TriggerDisposition.Queued,guidance.Scheduler.Disposition("navigation",spoken.TriggerId));
            var retry=Assert.Single(Plan().Triggers,trigger=>trigger.EventId.StartsWith("prefab:A1:",StringComparison.Ordinal)
                &&trigger.Kind==SpeechTriggerKind.Execution);
            Assert.DoesNotContain("\u7136\u540e",retry.Text);
            Assert.DoesNotContain(Plan().ActionPlanning,action=>action.EventId.StartsWith("prefab:A2:",StringComparison.Ordinal));
            return;
        }
        int before=retries.RouteReads.Count;
        var joined=Publish(5,true,true);
        Assert.Contains(retries.RouteReads.Skip(before),read=>read.Revision==5&&read.Missing.Count==0);
        Tick(joined,-550,-60,.75);
        Assert.Equal([3,4],runtime.CheckedSdkPassages);
        // The pending fork also depends on the road type of its newly published exit.
        Assert.Equal([2,3,4],runtime.RebuiltManeuverVisits);
        Assert.Equal(referenceBuilds+2,runtime.ReferenceBuildCount);
        Assert.Equal([3,4],runtime.RebuiltReferenceVisits);
        Assert.DoesNotContain(runtime.RebuiltSpeechActionIds,id=>id.StartsWith("prefab:A0:",StringComparison.Ordinal));
        Assert.DoesNotContain(runtime.HandedOffSpeechActionIds,id=>id.StartsWith("prefab:A0:",StringComparison.Ordinal));
        Assert.Same(finalized,Assert.Single(Plan().Sequences,sequence=>sequence.Id==finalized.Id));
        Assert.Equal(TriggerDisposition.Queued,guidance.Scheduler.Disposition("navigation",spoken.TriggerId));
        var actions=Assert.Single(guidance.Timeline.Sources,s=>s.Source=="navigation").ActionPlanning;
        var oldTail=Assert.Single(actions,action=>action.EventId.StartsWith("prefab:A2:",StringComparison.Ordinal));
        Assert.Contains(actions,action=>action.Kind==ManeuverKind.Destination);
        Tick(joined,9);
        Assert.Contains(queued,item=>item.EventId.StartsWith("prefab:A1:",StringComparison.Ordinal));
        Assert.DoesNotContain(queued,item=>item.EventId.StartsWith("destination:"));
        var changed=Publish(6,true,true,changed:true);
        Tick(changed,40,100,.75);
        Assert.Equal([4],runtime.CheckedSdkPassages);
        Assert.Equal([4],runtime.RebuiltManeuverVisits);
        Assert.Equal(referenceBuilds+3,runtime.ReferenceBuildCount);
        Assert.Equal([4],runtime.RebuiltReferenceVisits);
        var newTail=Assert.Single(Plan().ActionPlanning,action=>action.EventId==oldTail.EventId);
        Assert.Equal(oldTail.ExitAlong,newTail.ExitAlong);
        Assert.DoesNotContain(runtime.HandedOffSpeechActionIds,id=>id.StartsWith("prefab:A2:",StringComparison.Ordinal));
        Assert.Contains(queued,item=>item.EventId.StartsWith("prefab:A2:",StringComparison.Ordinal));
        Tick(changed,77,197);
        Assert.Contains(queued,item=>item.EventId.StartsWith("prefab:A2:",StringComparison.Ordinal)
            &&item.Stage==nameof(SpeechTriggerKind.Execution) && item.Text.Contains(NavigationPrompts.Action(ManeuverKind.Destination)));
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Trait("Interface", "RouteManeuverPlanning")]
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
        var initial=runtime.ProcessFrame(Data(route,0,Now),Publish(1,false),Now).Navigation!;
        Assert.Empty(initial.Upcoming);
        Assert.Equal([new MapObjectKey(MapObjectKind.Node,b.Uid)],Assert.Single(retries.RouteReads).Missing);
        var ready=Publish(2,true);
        Assert.Contains(retries.RouteReads,read=>read.Revision==2&&read.Missing.Count==0);
        using var source=new RoadPathSource(ready.Map,ready.PrefabPaths,confirmInOrder:true);
        var component=Assert.Single(source.GetRouteComponents(route, 0));
        Assert.Equal([first.Id,second.Id],component.Select(edge=>edge.Id));
        Assert.Equal([(0,1),(1,2)],component.SourceNodeRanges);
        var arrival=Assert.Single(runtime.ProcessFrame(Data(route,0,Now),ready,Now).Navigation!.Upcoming,
            action=>action.Kind==ManeuverKind.Destination);
        Assert.Equal(220,arrival.DistanceMeters,2);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Fact]
    public void ReplanDropsTheOldPassageWaitBeforeItsObjectIsPublished()
    {
        var native=new TruckLib.ScsMap.Map();
        var approach=Road.Add(native,Vector3.Zero,new(0,0,200),default);
        var obsolete=approach.Append(new(0,0,450));
        var other=Road.Add(native,new(60,0,210),new(60,0,450),default);
        var link=new RouteEdge("prefab:F1:0:1",approach.ForwardNode.Uid,other.Node.Uid,
            [new(0,0,200),new(60,0,210)]){Junction=new(2,2,1),NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=Vector3.UnitX};
        var straight=new RouteEdge("prefab:F1:0:2",link.StartNodeUid,999,[new(0,0,200),new(0,0,260)])
            {Junction=link.Junction,NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=Vector3.UnitZ};
        var oldRoute=RouteSnapshot.Parse([new(approach.Node.Uid,450,45),new(obsolete.Node.Uid,250,25),new(obsolete.ForwardNode.Uid,0,0)],Now);
        var newRoute=RouteSnapshot.Parse([new(approach.Node.Uid,500,50),new(approach.ForwardNode.Uid,300,30),
            new(other.Node.Uid,240,24),new(other.ForwardNode.Uid,0,0)],Now);
        var retries=new ObservedMapRetries();
        NearbyMapSnapshot Publish(long revision,bool includeObsolete)
        {
            var map=new TruckLib.ScsMap.Map();
            foreach(var node in native.Nodes)map.Nodes.Add(node.Key,node.Value);
            foreach(var road in new[]{approach,other})map.MapItems.Add(road.Uid,road);
            if(includeObsolete)map.MapItems.Add(obsolete.Uid,obsolete);
            var window=new NearbyMapSnapshot(map,[],[],[]){PrefabPaths=[link,straight],Retries=retries};
            retries.Owner.Adopt(window,revision);
            return window;
        }
        var guidance=new GuidanceCoordinator();
        using var runtime=new NavigationRuntime(guidance:guidance);
        var stable=NavigationRouteState.Empty.Accept(oldRoute);
        NavigationDiagnostic Drive(NearbyMapSnapshot window,float z)
        {
            var frame=Data(stable.CurrentSnapshot,z,Now) with{NavigationRoute=stable};
            guidance.Observe(frame,Now,processJourney:false);
            var diagnostic=runtime.ProcessFrame(frame,window,Now).Navigation!;
            guidance.Tick(frame,Now);
            return diagnostic;
        }
        var initial=Publish(1,false);
        Drive(initial,20);
        Assert.Equal([new MapObjectKey(MapObjectKind.Item,obsolete.Uid)],Assert.Single(retries.RouteReads).Missing);
        long version=guidance.RoutePlanVersion;
        stable=stable.Accept(newRoute);
        var rerouted=Drive(initial,20);
        Assert.True(guidance.RoutePlanVersion>version);
        Assert.Contains(rerouted.Upcoming,action=>action.Id.StartsWith("prefab:F1:",StringComparison.Ordinal));
        int reads=retries.RouteReads.Count;
        var late=Publish(2,true);
        Assert.Equal(reads,retries.RouteReads.Count);
        var result=Drive(late,30);
        var destination=Assert.Single(result.Upcoming,action=>action.Kind==ManeuverKind.Destination);
        Assert.Equal($"destination:{other.ForwardNode.Uid:X16}",destination.Id);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Fact]
    public void MapGeometryCompletionAndTrueRouteMeaningRebuildTheStructure()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        var partial=scene.Scene with{PrefabPaths=[]};
        runtime.ProcessFrame(Data(scene.Route,10,Now),partial,Now);
        Assert.Equal(1,runtime.StructureBuildCount);
        runtime.ProcessFrame(Data(scene.Route,20,Now),scene.Scene,Now);
        Assert.Equal(2,runtime.StructureBuildCount);
        Assert.NotNull(runtime.ProcessFrame(Data(scene.Route,30,Now),scene.Scene,Now).Navigation!.Next);
        Assert.Equal(2,runtime.StructureBuildCount);
        runtime.ProcessFrame(Data(scene.Route with{MayBeTruncated=true},40,Now),scene.Scene,Now);
        Assert.Equal(3,runtime.StructureBuildCount);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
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
            runtime.ProcessFrame(data, scene.Scene, Now);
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

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void SameTurnSurvivesMapShorteningButIsRebuiltForAChangedSdkGoal()
    {
        var scene=Scene();
        var map=scene.Scene.Map;
        var exit=map.MapItems.Values.OfType<Road>().Single(road=>road.ForwardNode.Uid==scene.Route.ConfirmedGoalUid);
        var extension=exit.Append(new(-900,0,730));
        var missing=new TruckLib.ScsMap.Map();
        foreach(var item in map.MapItems.Where(pair=>pair.Key!=exit.Uid))missing.MapItems.Add(item.Key,item.Value);
        foreach(var node in map.Nodes)missing.Nodes.Add(node.Key,node.Value);

        var guidance=new GuidanceCoordinator();
        using var runtime=new NavigationRuntime(guidance:guidance);
        var stable=NavigationRouteState.Empty.Accept(scene.Route);
        SpeechSequence Drive(NearbyMapSnapshot window)
        {
            var data=Data(stable.CurrentSnapshot,250,Now) with{NavigationRoute=stable};
            guidance.Observe(data,Now,processJourney:false);
            runtime.ProcessFrame(data,window,Now);
            guidance.Tick(data,Now);
            var plan=Assert.Single(guidance.Timeline.Sources,source=>source.Source=="navigation");
            return Assert.Single(plan.Sequences,sequence=>sequence.Id.StartsWith("prefab:ABC:",StringComparison.Ordinal));
        }

        var original=Drive(scene.Scene);
        var consumed=Assert.Single(original.Triggers,trigger=>trigger.Kind==SpeechTriggerKind.Overview);
        Assert.True(guidance.Scheduler.IsConsumed("navigation",consumed.Id));
        long oldVersion=guidance.RoutePlanVersion;
        Assert.Same(original,Drive(scene.Scene with{Map=missing}));
        Assert.Equal(oldVersion,guidance.RoutePlanVersion);
        Assert.Empty(runtime.HandedOffSpeechActionIds);

        var extended=scene.Route.Nodes.Select((node,index)=>index==scene.Route.Nodes.Count-1
            ?node with{DistanceToEndMeters=300}:node);
        stable=stable.Accept(RouteSnapshot.Parse(extended.Append(new(extension.ForwardNode.Uid,0,0)),Now));
        var rebuilt=Drive(scene.Scene);
        Assert.True(guidance.RoutePlanVersion>oldVersion);
        Assert.NotEqual(original.Id,rebuilt.Id);
        Assert.False(guidance.Scheduler.IsConsumed("navigation",consumed.Id));
        Assert.Contains(runtime.HandedOffSpeechActionIds,id=>id.StartsWith("prefab:ABC:",StringComparison.Ordinal));
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void TailContinuationIsPlannedBeforeTheLastActionHasFinished()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        NavigationManeuver action=new("turn",ManeuverKind.TurnLeft,300,"in","out"){EndDistanceMeters=340};
        var plan=planner.Build("session",Now,0,[action],true,false,true,scheduler,"frame",confirmedContinuationEndAlong:2000);
        var tail=Assert.Single(plan.Sequences,s=>s.Id.StartsWith("continuation:"));
        Assert.Equal(340,Assert.Single(tail.Triggers).AlongMeters);
        timeline.Publish(plan);scheduler.Update(timeline,Now,10);
        timeline.UpdateProgress("navigation","session",341,Now.AddSeconds(1),true);
        Assert.Contains(scheduler.Update(timeline,Now.AddSeconds(1),10),r=>r.Trigger.Text==NavigationPrompts.Continue()&&r.Disposition==TriggerDisposition.Queued);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void StructureRefinementReanchorsTheExecutionWindowWithoutRepeatingConsumedPreviews()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        NavigationManeuver M(double distance)=>new("turn",ManeuverKind.TurnLeft,distance,"in","out"){EndDistanceMeters=distance+38.879315};
        timeline.Publish(planner.Build("session",Now,0,[M(1000)],true,false,false,scheduler,"frame"));
        scheduler.Update(timeline,Now,10); // The initial overview is already consumed.
        const double distance=26.026826753338355,drift=60.58180618286133;
        double player=1000-drift-distance;
        var refined=planner.Build("session",Now,player,[M(distance)],true,false,false,scheduler,"frame");
        timeline.Publish(refined);
        Assert.Equal(player+distance,Assert.Single(refined.Events).AlongMeters,6);
        Assert.Equal(player+distance+38.879315,Assert.Single(refined.Sequences).EndAlongMeters!.Value,6);
        var due=scheduler.Update(timeline,Now,13.75);
        Assert.Contains(due,r=>r.Trigger.Kind==SpeechTriggerKind.Execution&&r.Disposition==TriggerDisposition.Queued);
        Assert.DoesNotContain(due,r=>r.Trigger.Kind==SpeechTriggerKind.Overview);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Trait("Interface", "RuntimeSpeechPlayback")]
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
            coordinator.Observe(data,Now,processJourney:false);runtime.ProcessFrame(data,scene.Scene,Now);coordinator.Tick(data,Now);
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

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void ClearingAndRestoringIdenticalSdkNodesRepublishesWithoutRebuildingGeometry()
    {
        var scene=Scene();var stable=NavigationRouteState.Empty.Accept(scene.Route);
        var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        void Step(bool cleared=false)
        {
            var data=Data(stable.CurrentSnapshot,250,Now) with{NavigationRoute=stable,RouteAvailability=stable.CurrentSnapshot.Availability};
            if(cleared)data=data with{Vehicle=data.Vehicle! with{NavigationDistanceRemainingMeters=0}};
            coordinator.Observe(data,Now);runtime.ProcessFrame(data,scene.Scene,Now);coordinator.Tick(data,Now);
        }
        Step();int builds=runtime.StructureBuildCount,events=runtime.EventPlanBuildCount;
        stable=stable.Accept(RouteSnapshot.Parse([],Now));Step(true);
        Assert.DoesNotContain(coordinator.Timeline.Sources,p=>p.Source=="navigation");
        stable=stable.Accept(scene.Route);Step();
        Assert.Contains(coordinator.Timeline.Sources,p=>p.Source=="navigation");
        Assert.Equal(builds,runtime.StructureBuildCount);Assert.Equal(events+1,runtime.EventPlanBuildCount);
    }
}
