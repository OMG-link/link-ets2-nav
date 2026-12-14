using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class NavigationDestinationTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.Parse("2026-11-13T00:00:00Z");
    private static readonly RouteEdge Road=new("road",10,20,[Vector3.Zero,new(0,0,100),new(100,0,100)]);
    private static RouteSnapshot Route()=>RouteSnapshot.Parse([new(10,3800,60),new(20,0,0)],Now);

    private static RouteComponent Path(int end=1,int count=2)=>new([Road],[(0,end)],count);

    [Fact]
    public void DestinationUsesWorldArcLengthAndStableTerminalIdentityInsteadOfScaledSdkRemaining()
    {
        var cue=NavigationDestination.Find(Route(),Path(),200,50)!;
        Assert.Equal(ManeuverKind.Destination,cue.Kind);
        Assert.Equal(150,cue.DistanceMeters);Assert.Equal(150,cue.EndDistanceMeters);
        Assert.Equal(cue.Id,NavigationDestination.Find(Route() with{Revision="recalculated"},Path(),200,75)!.Id);
        Assert.Null(cue.JunctionId);
    }

    [Fact]
    public void DestinationUsesTheSuppliedTerminalStation()
    {
        var cue=NavigationDestination.Find(Route(),Path(),240,50);
        Assert.Equal(190,cue!.DistanceMeters);
    }

    [Theory]
    [InlineData(true,0,20)]
    [InlineData(false,100,20)]
    [InlineData(false,0,30)]
    public void MissingTruncatedOrUnconfirmedTerminalNeverTurnsTheLoadedWindowIntoDestination(
        bool truncated,float remaining,ulong terminal)
    {
        var route=RouteSnapshot.Parse([new(10,3800,60),new(terminal,remaining,0)],Now) with{MayBeTruncated=truncated};
        Assert.Null(NavigationDestination.Find(route,Path(),200,50));
    }

    [Fact]
    public void EarlierVisitToTheTerminalUidCannotCreateAnArrival()
    {
        var sdk=RouteSnapshot.Parse([new(10,400,20),new(20,300,15),new(30,200,10),new(20,0,0)],Now);
        Assert.Null(NavigationDestination.Find(sdk,Path(end:1,count:4),200,0));
        var incomplete=RouteSnapshot.Parse([new(10,200,10),new(20,100,5),new(30,0,0)],Now);
        Assert.Null(NavigationDestination.Find(incomplete,Path(end:1,count:3),200,0));
        var loop=new RouteComponent([Road,new("out",20,30,[new(100,0,100),new(150,0,100)]),
            new("back",30,20,[new(150,0,100),new(100,0,100)])],[(0,1),(1,2),(2,3)],4);
        Assert.Equal(300,NavigationDestination.Find(sdk,loop,300,0)!.DistanceMeters);
    }

    [Fact]
    public void SilentMergeIsAnIndependentBarrierForFollowingSpeechAndCombinedWording()
    {
        var before=new NavigationManeuver("before",ManeuverKind.TurnRight,65,"a","b")
            {EndDistanceMeters=75,JunctionId="before"};
        var merge=new NavigationManeuver("merge",ManeuverKind.Merge,80,"b","c")
            {EndDistanceMeters=100,JunctionId="merge",AnnouncementMode=NavigationAnnouncementMode.SilentPassage};
        var next=new NavigationManeuver("next",ManeuverKind.TurnLeft,110,"c","d"){EndDistanceMeters=150,JunctionId="next"};
        var scheduler=new SpeechTriggerScheduler();
        var timeline=new GuidanceTimeline();
        var plan=new NavigationEventPlanner().Build("s",Now,0,[before,merge,next],true,false,false,scheduler);
        timeline.Publish(plan);
        Assert.Empty(Assert.Single(plan.Sequences,sequence=>sequence.Id.StartsWith("merge@")).Triggers);
        var execution=Assert.Single(plan.Triggers,t=>t.EventId.StartsWith("before@")&&t.Kind==SpeechTriggerKind.Execution);
        Assert.Equal(NavigationPrompts.Execute(ManeuverKind.TurnRight),execution.Text);

        timeline.UpdateProgress("navigation","s",99,Now,true);
        Assert.DoesNotContain(scheduler.Update(timeline,Now,35),result=>result.Event.Id.StartsWith("next@")&&result.Disposition==TriggerDisposition.Queued);
        timeline.UpdateProgress("navigation","s",100,Now,true);
        Assert.DoesNotContain(scheduler.Update(timeline,Now,35),result=>result.Event.Id.StartsWith("next@")&&result.Disposition==TriggerDisposition.Queued);
        timeline.UpdateProgress("navigation","s",101,Now,true);
        Assert.StartsWith("next@",Assert.Single(scheduler.Update(timeline,Now,35),
            result=>result.Disposition==TriggerDisposition.Queued).Event.Id);
    }

    [Fact]
    public void PlannerPrearrangesDestinationAfterPreviousActionEndAndDoesNotCallItANumberedJunction()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        var turn=new NavigationManeuver("turn",ManeuverKind.TurnLeft,100,"a","b"){EndDistanceMeters=150,JunctionId="turn"};
        var straight=new NavigationManeuver("straight",ManeuverKind.Straight,180,"b","c"){EndDistanceMeters=190,JunctionId="straight"};
        var destination=new NavigationManeuver("destination",ManeuverKind.Destination,300,"c","d"){EndDistanceMeters=300};
        var plan=planner.Build("s",Now,0,[turn,straight,destination],true,false,false,scheduler);
        var overview=Assert.Single(plan.Triggers,t=>t.EventId.StartsWith("destination@")&&t.Kind==SpeechTriggerKind.Overview);
        Assert.Equal(150,overview.AlongMeters);Assert.True(overview.StrictCrossing);
        Assert.Equal("一百五十米后，到达目的地",overview.Text);
        Assert.DoesNotContain(plan.Triggers,t=>t.Id.Contains(":through:"));
        Assert.DoesNotContain(plan.Triggers,t=>t.Text.Contains("个路口"));
        Assert.Equal("到达目的地附近，导航结束",Assert.Single(plan.Triggers,
            t=>t.EventId.StartsWith("destination@")&&t.Kind==SpeechTriggerKind.Execution).Text);
        timeline.Publish(plan);scheduler.Update(timeline,Now,0);
        timeline.Publish(plan with{PlayerAlongMeters=280});
        Assert.Contains(scheduler.Update(timeline,Now,0),r=>r.Disposition==TriggerDisposition.Queued&&r.Trigger.EventId.StartsWith("destination@"));
        Assert.Empty(scheduler.Update(timeline,Now,0));
    }

    [Fact]
    public void DestinationSharesAllOrdinaryDistanceStagesAndTheTwentyMeterExecutionPoint()
    {
        var cue=new NavigationManeuver("destination",ManeuverKind.Destination,6000,"a","b"){EndDistanceMeters=6000};
        var plan=new NavigationEventPlanner().Build("s",Now,0,[cue],true,false,false,new());
        foreach(int stage in new[]{1000,500,200,100})
            Assert.Contains(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Advance&&t.AlongMeters==6000-stage
                &&t.Text==NavigationPrompts.AtDistance(ManeuverKind.Destination,stage));
        Assert.Contains(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&t.AlongMeters==5980);
        Assert.DoesNotContain(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Advance&&t.AlongMeters==4000);
    }

    [Fact]
    public void TerminalOwnershipWaitsThenPublishesTheSameNamedPlanAsTheCompleteMap()
    {
        var map=new TruckLib.ScsMap.Map();
        var road=TruckLib.ScsMap.Road.Add(map,Vector3.Zero,new(0,0,180),default);
        ulong terminal=road.ForwardNode.Uid;
        var prefab=new Prefab{Uid=81,Nodes=[road.ForwardNode]};
        ((Node)road.ForwardNode).ForwardItem=prefab;
        var key=new MapObjectKey(MapObjectKind.Item,prefab.Uid);
        var retries=new ObservedMapRetries();
        var missing=new MissingMapObjects([key],"Terminal ownership is loading.");
        var initial=new NearbyMapSnapshot(map,[],[],[]){Retries=retries,MissingConnection=uid=>
            uid==terminal?missing:new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,"No continuation.")};
        var completeMap=new TruckLib.ScsMap.Map();
        foreach(var (uid,node) in map.Nodes)completeMap.Nodes.Add(uid,node);
        foreach(var (uid,item) in map.MapItems)completeMap.MapItems.Add(uid,item);
        completeMap.MapItems.Add(prefab.Uid,prefab);
        var ready=initial with{Map=completeMap,MissingConnection=uid=>GameDataManager.DescribeMissingNativeObjects(completeMap,uid),
            Companies=new([new(80,prefab.Uid,"depot","city","Depot Name")],[prefab])};
        var sdk=RouteSnapshot.Parse([new(road.Node.Uid,180,30),new(terminal,0,0)],Now);
        var frame=new GameDataSnapshot(new(0,0,0,.5,0,180,true,false,1,Now),sdk,sdk.Availability,"s",true);
        var guidance=new GuidanceCoordinator();
        var logs=new List<string>();
        using var runtime=new NavigationRuntime(guidance:guidance,log:logs.Add);
        retries.Owner.Adopt(initial,1);
        guidance.Observe(frame,Now,processJourney:false);
        runtime.ProcessFrame(frame,initial,Now);
        var partial=Assert.Single(guidance.Timeline.Sources,plan=>plan.Source=="navigation");
        Assert.Empty(partial.ActionPlanning);
        Assert.Empty(partial.Sequences);
        Assert.Equal(180,partial.NavigationResumeAlong!.Value,3);
        Assert.Equal(1,retries.Waits);
        runtime.ProcessFrame(frame,initial,Now);
        var wait=Assert.Single(logs,line=>line.StartsWith("Destination map data pending:"));
        Assert.Contains($"terminal={terminal:X16}",wait);
        Assert.Contains($"{prefab.Uid:X16}",wait);
        Assert.DoesNotContain(logs,line=>line.StartsWith("Route connection resolution failed")||line.StartsWith("Unresolved road fork"));

        retries.Owner.Adopt(ready,2);
        runtime.ProcessFrame(frame,ready,Now);
        var completed=Assert.Single(guidance.Timeline.Sources,plan=>plan.Source=="navigation");
        Assert.Contains(completed.Triggers,trigger=>trigger.Text.Contains("Depot Name",StringComparison.Ordinal));
        Assert.Equal(1,retries.CompletedReads);
        var fresh=new GuidanceCoordinator();
        using var fullRuntime=new NavigationRuntime(guidance:fresh);
        fresh.Observe(frame,Now,processJourney:false);
        fullRuntime.ProcessFrame(frame,ready,Now);
        var full=Assert.Single(fresh.Timeline.Sources,plan=>plan.Source=="navigation");
        Assert.True(NavigationEventPlanner.Equivalent(Assert.Single(full.Sequences),Assert.Single(completed.Sequences)));
    }

    [Theory]
    [InlineData("generic")]
    [InlineData("named")]
    [InlineData("unnamed")]
    [InlineData("multiple")]
    public void TerminalWaitsForBothPrefabsAndIgnoresTheirUnrelatedReferences(string example)
    {
        var terminal=new Node {Uid=20,Position=new(100,0,100)};
        var unrelated=new Node {Uid=30};
        var a=new Prefab {Uid=81,Nodes=[terminal,unrelated]};
        var b=new Prefab {Uid=82,Nodes=[terminal]};
        terminal.BackwardItem=a;
        terminal.ForwardItem=b;
        var bus=new BusStop {Uid=83};
        a.SlaveItems.Add(bus);
        CompanyPlace[] companies=example switch
        {
            "named"=>[new(91,a.Uid,"named","town","Depot")],
            "unnamed"=>[new(91,a.Uid,"unnamed","town",null)],
            "multiple"=>[new(91,a.Uid,"named","town","Depot"),new(92,b.Uid,"other","town","Other")],
            _=>[]
        };
        var path=Path();
        var planner=new NavigationStructurePlanner();
        NavigationStructurePlan Build(Prefab[] loaded,NavigationStructurePlan? previous=null)
        {
            var map=new TruckLib.ScsMap.Map();
            map.Nodes.Add(terminal.Uid,terminal);
            foreach(var prefab in loaded)map.MapItems.Add(prefab.Uid,prefab);
            var nearby=new NearbyMapSnapshot(map,[],[],[])
                {PrefabPaths=[Road],Companies=new(companies,loaded),MissingConnection=_=>throw new InvalidOperationException()};
            using var paths=new RoadPathSource(nearby);
            return planner.Build(path,Route(),nearby,paths,null,path.SourceNodeIndices,previous:previous);
        }
        var empty=Build([]);
        Assert.Equal([81ul,82ul],empty.DestinationWait!.Keys.Select(key=>key.Uid));
        var partial=Build([a],empty);
        Assert.Equal(82ul,Assert.Single(partial.DestinationWait!.Keys).Uid);
        Assert.Empty(partial.Failures);
        Assert.DoesNotContain(partial.Actions,action=>action.Kind==ManeuverKind.Destination);
        var full=Build([a,b],partial);
        Assert.Null(full.DestinationWait);
        var action=Assert.Single(full.Actions);
        Assert.Equal(example=="named"?"Depot":null,action.DestinationCompanyName);
        Assert.Equal(Build([a,b]).Actions,full.Actions);
    }

    [Fact]
    public void RuntimePublishesActualRouteTailDestinationAndSpeaksOnlyOnceAtExecution()
    {
        var map=new TruckLib.ScsMap.Map();var road=TruckLib.ScsMap.Road.Add(map,Vector3.Zero,new(0,0,200),default);
        var route=RouteSnapshot.Parse([new(road.Node.Uid,3800,60),new(road.ForwardNode.Uid,0,0)],Now);
        var spoken=new List<string>();var runtime=new NavigationRuntime(log:spoken.Add);var nearby=new NearbyMapSnapshot(map,[],[],[]);
        GameDataSnapshot Data(double z)=>new(new(0,0,z,.5,0,380,true,false,1,Now),route,RouteAvailability.Available,"s",true){NavigationRoute=NavigationRouteState.Empty.Accept(route)};
        var first=runtime.ProcessFrame(Data(50),nearby,Now).Navigation!;
        Assert.Equal(150,Assert.Single(first.Upcoming).DistanceMeters,1);
        Assert.Equal(ManeuverKind.Destination,first.Next!.Kind);
        Assert.Equal("一百五十米后，到达目的地",first.LastSpoken);
        Assert.Equal("到达目的地附近，导航结束",runtime.ProcessFrame(Data(180),nearby,Now).Navigation!.LastSpoken);
        Assert.Equal("到达目的地附近，导航结束",runtime.ProcessFrame(Data(181),nearby,Now).Navigation!.LastSpoken);
        Assert.Single(spoken,s=>s.StartsWith("Navigation instruction: 到达目的地附近，导航结束",StringComparison.Ordinal));
    }
}
