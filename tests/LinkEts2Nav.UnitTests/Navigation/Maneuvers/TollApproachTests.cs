using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class TollApproachTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static Vector3 P(float x,float z=0) => new(x,0,z);
    private static RouteEdge Road(ulong from,ulong to,float start,float end) => new($"road:{from}:{to}",from,to,[P(start),P(end)]);
    private static RouteEdge Prefab(ulong uid,ulong from,ulong to,params Vector3[] points)
        => new($"prefab:{uid:X16}:0:1",from,to,points);
    private static RouteSnapshot Sdk(params ulong[] nodes)
        => RouteSnapshot.Parse(nodes.Select((uid,index)=>new RouteNode(uid,(nodes.Length-index-1)*100,10)),Now);
    private static RouteComponent Component(params RouteEdge[] edges)
        => new([..edges],edges.Select((_,visit)=>(visit,visit+1)).ToList(),edges.Length+1);

    [Theory]
    [InlineData("/prefab2/tollgate/tollgate_storebaeltsbroen_poc.ppd",true)]
    [InlineData("/prefab2/tollgate/weigh_station_small_tr_blke.ppd",false)]
    [InlineData("/prefab2/tollgate/weigh_station_tr_blke.ppd",false)]
    [InlineData("/ordinary/entry_TollGate_shared.PPD",true)]
    [InlineData("/ordinary/toll_plaza.ppd",false)]
    [InlineData("/ordinary/peage_plaza.ppd",false)]
    public void OnlyThePrefabNameClassifiesTheTollStation(string resource,bool toll)
        => Assert.Equal(toll,TollStationRoutePlanner.IsTollStation(resource));

    [Theory]
    [InlineData(false,false,1)]
    [InlineData(true,false,1)]
    [InlineData(true,true,2)]
    public void ConnectedStationsShareAnEntranceWhileAnOrdinaryPassageSeparatesThem(bool second,bool separated,int expected)
    {
        var approach=Road(9,1,0,900);
        var first=Prefab(45,1,2,P(900),P(1000));
        var gap=Road(2,3,1000,1200);
        var next=separated?Prefab(46,3,4,P(1200),P(1300)):Prefab(46,2,4,P(1000),P(1100));
        RouteEdge[] edges=!second?[approach,first]:separated?[approach,first,gap,next]:[approach,first,next];
        var route=Component(edges);
        var sdk=Sdk([9,..edges.Select(edge=>edge.EndNodeUid)]);
        var nearby=new NearbyMapSnapshot(new(),[],[],[]) { PrefabPaths=edges,TollStations=new HashSet<ulong>{45,46} };
        using var paths=new RoadPathSource(nearby);
        var plan=new NavigationStructurePlanner().Build(route,sdk,nearby,paths,null,route.SourceNodeIndices);
        var actions=plan.Actions.Where(action=>action.Kind==ManeuverKind.ApproachTollGate).ToArray();
        Assert.Equal(expected,actions.Length);
        Assert.Equal(900,actions[0].DistanceMeters);
        Assert.Equal(second&&!separated?1100:1000,actions[0].EndDistanceMeters);
        Assert.Equal(second&&!separated?next.Id:first.Id,actions[0].ExitId);
        if(separated)Assert.Equal(1200,actions[1].DistanceMeters);

        var speech=new NavigationEventPlanner().Build("s",Now,0,actions,true,false,false,new(),
            confirmedRouteEndAlong:plan.ConfirmedUntil,routeEndKnown:true);
        Assert.Equal(expected,speech.Sequences.Count);
        var firstSequence=speech.Sequences.First();
        Assert.Contains(firstSequence.Triggers,t=>t.Kind==SpeechTriggerKind.Advance&&t.Text.Contains("收费站"));
        Assert.Equal(NavigationPrompts.TollApproachText,Assert.Single(firstSequence.Triggers,t=>t.Kind==SpeechTriggerKind.Execution).Text);
        Assert.DoesNotContain(speech.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&Math.Abs(t.AlongMeters-1000)<.001);
    }

    [Fact]
    public void WholeStationSuppressesOrdinaryJunctionActionsAndConstrainsTheNextPreview()
    {
        var approach=Road(9,1,0,700);
        var first=Prefab(45,1,2,P(700),P(800));
        var bend=Prefab(46,2,3,P(800),P(845),P(845,-45)) with
        { Junction=new(2,2,1),NativeEntryTangent=Vector3.UnitX,NativeExitTangent=-Vector3.UnitZ };
        var innerAlternative=Prefab(46,2,5,P(800),P(920)) with
        { Junction=bend.Junction,NativeEntryTangent=Vector3.UnitX,NativeExitTangent=Vector3.UnitX };
        var gap=new RouteEdge("gap",3,6,[P(845,-45),P(845,-49)]);
        var next=Prefab(47,6,7,P(845,-49),P(855,-61),P(875,-61)) with
        { Junction=bend.Junction,NativeEntryTangent=-Vector3.UnitZ,NativeExitTangent=Vector3.UnitX };
        var straight=Prefab(47,6,8,P(845,-49),P(845,-79)) with
        { Junction=bend.Junction,NativeEntryTangent=-Vector3.UnitZ,NativeExitTangent=-Vector3.UnitZ };
        var route=Component(approach,first,bend,gap,next);
        var sdk=Sdk(9,1,2,3,6,7);
        var nearby=new NearbyMapSnapshot(new(),[],[],[])
        { PrefabPaths=[approach,first,bend,innerAlternative,gap,next,straight],TollStations=new HashSet<ulong>{45,46} };
        using var paths=new RoadPathSource(nearby);
        var planner=new NavigationStructurePlanner();
        var ordinary=planner.Build(route,sdk,nearby with{TollStations=new HashSet<ulong>()},paths,null,route.SourceNodeIndices);
        Assert.Contains(ordinary.Actions,action=>action.Kind==ManeuverKind.TurnLeft&&action.DistanceMeters==800);
        var plan=planner.Build(route,sdk,nearby,paths,null,route.SourceNodeIndices);
        var toll=Assert.Single(plan.Actions,action=>action.Kind==ManeuverKind.ApproachTollGate);
        var turn=Assert.Single(plan.Actions,action=>action.Kind is ManeuverKind.TurnLeft or ManeuverKind.TurnRight);
        Assert.Equal(890,toll.EndDistanceMeters);
        Assert.Equal(894,turn.DistanceMeters,3);
        Assert.DoesNotContain(plan.Actions,action=>action.DistanceMeters>700&&action.DistanceMeters<890);
        Assert.DoesNotContain(plan.Merges,merge=>merge.SourceVisitIndex is 1 or 2);

        var previous=new NavigationManeuver("preceding",ManeuverKind.TurnLeft,640,"before","approach")
            { EntryDistanceMeters=640,EndDistanceMeters=660,JunctionId="preceding" };
        var scheduler=new SpeechTriggerScheduler();
        var speech=new NavigationEventPlanner().Build("s",Now,0,[previous,toll,turn],true,false,false,scheduler,
            confirmedRouteEndAlong:plan.ConfirmedUntil,routeEndKnown:true);
        var tollPlan=Assert.Single(speech.ActionPlanning,action=>action.Kind==ManeuverKind.ApproachTollGate);
        var turnPlan=Assert.Single(speech.ActionPlanning,action=>action.Kind==turn.Kind);
        Assert.Equal(890,turnPlan.FirstAlong);
        Assert.True(turnPlan.RequiresCrossing);
        Assert.Contains(speech.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&t.Text.Contains("然后")&&t.Text.Contains("收费站"));

        var timeline=new GuidanceTimeline();
        timeline.Publish(speech);
        foreach(int x in new[]{640,690,720,800,870,890,891})
        {
            timeline.UpdateProgress(speech.Source,speech.SessionId,x,Now.AddSeconds(x),true);
            var due=scheduler.Update(timeline,Now.AddSeconds(x),10).Where(item=>item.Disposition==TriggerDisposition.Queued).ToArray();
            Assert.Equal(x==891,due.Any(item=>item.Event.Id==turnPlan.EventId));
            if(x is 720 or 800 or 870) Assert.DoesNotContain(due,item=>item.Event.Id==tollPlan.EventId);
        }
    }

    [Fact]
    public void MissingConnectionWaitsAtTheWholeStationsEntranceAndRebuildMatchesCompleteMap()
    {
        var first=Prefab(45,1,2,P(0),P(100));
        var second=Prefab(46,2,3,P(100),P(200));
        var exit=Road(3,4,200,450);
        var sdk=Sdk(1,2,3,4);
        var issue=new MissingMapObjects([new(MapObjectKind.Item,46)],"The second native toll passage has not been published.");
        var partialMap=new NearbyMapSnapshot(new(),[],[],[])
        { PrefabPaths=[first,exit],TollStations=new HashSet<ulong>{45},MissingConnection=_=>issue };
        var completeMap=partialMap with{PrefabPaths=[first,second,exit],TollStations=new HashSet<ulong>{45,46},MissingConnection=null};
        using var partialPaths=new RoadPathSource(partialMap,confirmInOrder:true);
        var partialRoute=Assert.Single(partialPaths.GetRouteComponents(sdk, 0));
        var planner=new NavigationStructurePlanner();
        var partial=planner.Build(partialRoute,sdk,partialMap,partialPaths,null,partialRoute.SourceNodeIndices);
        Assert.Empty(partial.Actions);
        Assert.Equal(0,partial.FirstPendingVisit);
        Assert.Equal(0,partial.ActionConfirmedUntil);
        Assert.Equal(issue.Keys,Assert.Single(partial.Dependencies).Issue.Keys);
        using var completePaths=new RoadPathSource(completeMap,confirmInOrder:true);
        var completeRoute=Assert.Single(completePaths.GetRouteComponents(sdk, 0));
        var rebuilt=planner.Build(completeRoute,sdk,completeMap,completePaths,null,completeRoute.SourceNodeIndices,
            previous:partial,firstChangedVisit:1);
        var complete=new NavigationStructurePlanner().Build(completeRoute,sdk,completeMap,completePaths,null,completeRoute.SourceNodeIndices);
        Assert.Equal(complete.Actions,rebuilt.Actions);
        Assert.Equal(200,Assert.Single(rebuilt.Actions,action=>action.Kind==ManeuverKind.ApproachTollGate).EndDistanceMeters);
        Assert.Empty(rebuilt.Dependencies);
    }

    [Fact]
    public void ATruncatedSdkTailInsideTheStationHasNoInventedExit()
    {
        var first=Prefab(45,1,2,P(0),P(100));
        var route=Component(first);
        var available=Sdk(1,2);
        var nearby=new NearbyMapSnapshot(new(),[],[],[]) {PrefabPaths=[first],TollStations=new HashSet<ulong>{45}};
        using var paths=new RoadPathSource(nearby);
        var planner=new NavigationStructurePlanner();
        var partial=planner.Build(route,available with{MayBeTruncated=true},nearby,paths,null,route.SourceNodeIndices);
        Assert.Empty(partial.Actions);
        Assert.Equal(0,partial.FirstPendingVisit);
        Assert.Empty(partial.Dependencies);

        var complete=planner.Build(route,available,nearby,paths,null,route.SourceNodeIndices,previous:partial);
        Assert.Equal(100,Assert.Single(complete.Actions,action=>action.Kind==ManeuverKind.ApproachTollGate).EndDistanceMeters);
    }

    [Fact]
    public void RepeatedTraversalKeepsIndependentPassageIdentitiesAcrossSuffixUpdates()
    {
        var first=Prefab(45,1,2,P(0),P(100));
        var second=Prefab(46,2,3,P(100),P(200));
        var loop=new RouteEdge("loop",3,1,[P(200),P(200,50),P(0,50),P(0)]);
        var route=Component(first,second,loop,first,second);
        var sdk=Sdk(1,2,3,1,2,3);
        var state=NavigationRouteState.Empty.Accept(sdk);
        var nearby=new NearbyMapSnapshot(new(),[],[],[]) { PrefabPaths=[first,second,loop],TollStations=new HashSet<ulong>{45,46} };
        using var paths=new RoadPathSource(nearby);
        var structure=new NavigationStructurePlanner().Build(route,sdk,nearby,paths,null,route.SourceNodeIndices);
        var tracker=new SdkPassageIdentity();
        var passages=tracker.Update(route,0,state);
        var tolls=structure.Actions.Where(action=>action.Kind==ManeuverKind.ApproachTollGate).ToArray();
        var entered=SpecialStructureRouteRanges.BindPassage(tolls[0],passages,0);
        var repeated=SpecialStructureRouteRanges.BindPassage(tolls[1],passages,3);
        Assert.NotEqual(entered.Id,repeated.Id);
        var advanced=state.Accept(Sdk(3,1,2,3));
        Assert.Same(state.FullRoute,advanced.FullRoute);
        Assert.Equal(repeated.Id,SpecialStructureRouteRanges.BindPassage(tolls[1],tracker.Update(route,3,advanced),3).Id);
        var speech=new NavigationEventPlanner().Build("s",Now,0,[entered,repeated],true,false,false,new(),
            confirmedRouteEndAlong:structure.ConfirmedUntil,routeEndKnown:true);
        Assert.Equal(2,speech.Triggers.Count(t=>t.Kind==SpeechTriggerKind.Execution));
        Assert.Equal(2,speech.Sequences.Count);
    }
}
