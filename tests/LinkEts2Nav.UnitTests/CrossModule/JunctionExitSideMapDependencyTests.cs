using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "LaneManeuverSeam")]
[Trait("Interface", "RouteManeuverPlanning")]
public sealed class JunctionExitSideMapDependencyTests
{
    private static RouteEdge Passage(ulong from,ulong to,int[] chain,NativeLaneGeometry geometry,
        RoadJoinPriority? join=null,RoadJoinPriority? split=null,int entryOrder=0)
    {
        var points=new List<Vector3>();var starts=new List<int>();
        foreach(int id in chain)
        {
            starts.Add(points.Count);var curve=geometry.Curves.Single(c=>c.Index==id);
            points.AddRange(Enumerable.Range(0,17).Select(i=>curve.Position(i/16f)));
        }
        var path=new PrefabLanePath(42,from,to,entryOrder,0,entryOrder,0,2,1,chain,points,new LanePolyline(points).Length)
            {NativeGeometry=geometry,CurveStartPointIndices=starts};
        return new($"prefab:000000000000002A:{from}:{to}",from,to,points)
            {LanePaths=[path],JoinPriority=join,SplitPriority=split};
    }
    private static NativeLaneCurve Curve(int id,Vector3 start,Vector3 end,int[] next,int[] previous)
        =>new(id,start,end,end-start,end-start,next,previous);

    [Fact]
    public void ReverseWalkMissingUpstreamRemainsTypedThroughTheProductionProjection()
    {
        var geometry=NativeLaneFixture.WithInterfaces(42,
            [Curve(0,Vector3.Zero,new(100,0,0),[],[]),Curve(1,new(0,0,4),new(100,0,4),[],[])]);
        var priority=new RoadJoinPriority(20,[],[],8,"known main outlet");
        var main=Passage(10,20,[0],geometry,split:priority);
        var side=Passage(10,30,[1],geometry,split:priority,entryOrder:1);
        var missing=new MissingMapObjects([new(MapObjectKind.Item,34)],"upstream window seam");
        var index=ComponentContinuityIndex.Build(new([main,side]),_=>missing);
        Assert.Equal(ComponentContinuityKind.NeedsMapObjects,index.ForExit(main.Id)!.Kind);
        Assert.Equal(ComponentContinuityKind.NeedsMapObjects,index.ForExit(side.Id)!.Kind);
        Assert.IsType<MissingMapObjects>(index.ForExit(side.Id)!.Issue);
        var result=ComponentManeuverProjection.Build([main],0,[],index.Exits,main.LanePaths[0]);
        Assert.Empty(result.Actions);
        Assert.IsType<MissingMapObjects>(Assert.Single(result.Issues));
        Assert.Equal(new NavigationUnresolvedSpan(0,RouteGeometry.Length(main)){NeedsMapObjects=true},Assert.Single(result.Unresolved));
        var planner=new ComponentManeuverPlanner();RouteEdge[] graph=[main,side];
        planner.UseIndex(graph,index);
        Assert.Empty(planner.Build([main],graph)[0]);
        Assert.IsType<MissingMapObjects>(Assert.Single(planner.Issues));
        Assert.Equal(result.Unresolved,planner.Unresolved);
    }

    [Fact]
    public void PendingExitKeepsTheConfirmedEntranceAtTheSameVisit()
    {
        var geometry=NativeLaneFixture.WithInterfaces(42,
            [Curve(0,Vector3.Zero,new(40,0,0),[2],[]),Curve(1,new(0,0,15),new(40,0,0),[2],[]),
             Curve(2,new(40,0,0),new(60,0,0),[3,4],[0,1]),
             Curve(3,new(60,0,0),new(100,0,0),[],[2]),Curve(4,new(60,0,0),new(100,0,25),[],[2])]);
        var missing=new MissingMapObjects([new(MapObjectKind.Item,34)],"outlet scoring window seam");
        var join=new RoadJoinPriority(10,[],[],8,"known main entrance");
        RouteEdge[] graph=[Passage(10,20,[0,2,3],geometry,join) with{SplitPriorityDependency=missing},
            Passage(10,30,[0,2,4],geometry,join) with{SplitPriorityDependency=missing},
            Passage(11,20,[1,2,3],geometry,join) with{SplitPriorityDependency=missing},
            Passage(11,30,[1,2,4],geometry,join) with{SplitPriorityDependency=missing}];
        var index=ComponentContinuityIndex.Build(new(graph));var selected=graph[0];
        var entry=index.ForEntry(selected.Id)!;
        Assert.Equal(ComponentContinuityKind.Main,entry.Kind);Assert.Equal(2,entry.LegalExitCount);
        Assert.All(index.Entries.Where(f=>f.LegalExitCount>=2),f=>Assert.NotNull(index.ForExit(f.EdgeId)));
        Assert.Equal(ComponentContinuityKind.NeedsMapObjects,index.ForExit(selected.Id)!.Kind);
        Assert.IsType<MissingMapObjects>(index.ForExit(selected.Id)!.Issue);
        var result=ComponentManeuverProjection.Build([selected],0,[entry],index.Exits,selected.LanePaths[0]);
        Assert.True(Assert.Single(result.Actions).IsMainRoadContinuation);
        Assert.NotEmpty(result.Issues);Assert.All(result.Issues,i=>Assert.IsType<MissingMapObjects>(i));
        Assert.NotEmpty(result.Unresolved);
    }

    [Fact]
    public void SilentMergeKeepsItsBoundaryWhileTheSelectedExitWaitsForTheOtherOutlet()
    {
        var geometry=NativeLaneFixture.WithInterfaces(42,
            [Curve(0,Vector3.Zero,new(100,0,0),[2],[]),Curve(1,new(0,0,20),new(100,0,0),[2],[]),
             Curve(2,new(100,0,0),new(180,0,0),[3,4],[0,1]),
             Curve(3,new(180,0,0),new(220,0,0),[],[2]),Curve(4,new(180,0,0),new(220,0,20),[],[2])]);
        var priority=RoadJoinPriorityScorer.Evaluate([new(10,1,0,0,10),new(11,1,0,0,10)]);
        var selected=Passage(10,20,[0,2,3],geometry,join:priority);
        var otherEntry=Passage(11,20,[1,2,3],geometry,join:priority);
        var entry=ComponentContinuityIndex.Build(new([selected,otherEntry])).ForEntry(selected.Id)!;
        Assert.Equal(ComponentContinuityKind.UnprioritizedMerge,entry.Kind);
        ComponentBoundary Boundary(double distance)=>new(selected.Id,distance,new((float)distance,0,0))
            {StartNodeUid=10,EndNodeUid=20};
        var exit=entry with{Kind=ComponentContinuityKind.Natural,ActionPoint=Boundary(180),LifecycleEnd=Boundary(220),
            LegalExitCount=2,EntryLaneCount=2};
        var dependency=new MissingMapObjects([new(MapObjectKind.Item,34)],"neighboring outlet");
        var otherExit=exit with{EdgeId="prefab:000000000000002A:10:30",ExitNodeUid=30,
            Kind=ComponentContinuityKind.NeedsMapObjects,Issue=dependency,ExitTurnRadians=.3};
        var pending=ComponentManeuverProjection.Build([selected],0,[entry],[exit,otherExit],selected.LanePaths[0]);
        var merge=Assert.Single(pending.Actions);
        Assert.Equal(NavigationAnnouncementMode.SilentPassage,merge.AnnouncementMode);
        Assert.Equal(100,merge.EndDistanceMeters!.Value,5);
        Assert.Equal(dependency,Assert.Single(pending.Issues));
        Assert.True(Assert.Single(pending.Unresolved).NeedsMapObjects);

        var ready=ComponentManeuverProjection.Build([selected],0,[entry],
            [exit,otherExit with{Kind=ComponentContinuityKind.Main,Issue=null}],selected.LanePaths[0],pending.SilentMerge,RouteGeometry.Stations([selected]));
        Assert.Empty(ready.Issues);
        Assert.Same(merge,ready.Actions[0]);
        var outlet=Assert.Single(ready.Actions,action=>action.Kind==ManeuverKind.ChooseLanes);
        var destination=new NavigationManeuver("goal",ManeuverKind.Destination,400,"tail","tail"){EndDistanceMeters=400};
        var scheduler=new SpeechTriggerScheduler();
        var timeline=new GuidanceTimeline();
        var planner=new NavigationEventPlanner();
        var now=DateTimeOffset.UnixEpoch;
        timeline.Publish(planner.Build("s","r",now,0,[merge,destination],true,false,false,scheduler,"road",
            unresolvedSpans:pending.Unresolved,confirmedRouteEndAlong:400,routeEndKnown:true));
        Assert.Empty(timeline.Sources.Single().Triggers);
        var silentSeries=Assert.Single(timeline.Sources.Single().Sequences);
        Assert.Equal(100,silentSeries.EndAlongMeters!.Value,5);

        var published=planner.Build("s","r",now,0,[..ready.Actions,destination],true,false,false,scheduler,"road",
            confirmedRouteEndAlong:400,routeEndKnown:true);
        timeline.Publish(published);
        Assert.Same(silentSeries,Assert.Single(published.Sequences,sequence=>sequence.Id==silentSeries.Id));
        var preview=Assert.Single(published.Triggers,trigger=>trigger.EventId.StartsWith(outlet.Id)&&trigger.Kind==SpeechTriggerKind.Overview);
        Assert.Equal(100,preview.AlongMeters,5);
        Assert.True(preview.StrictCrossing);
        foreach(double position in new[]{99,100})
        {
            timeline.UpdateProgress("navigation","s",position,now,true);
            Assert.DoesNotContain(scheduler.Update(timeline,now,0),result=>result.Disposition==TriggerDisposition.Queued);
        }
        timeline.UpdateProgress("navigation","s",101,now,true);
        Assert.Equal(preview.Id,Assert.Single(scheduler.Update(timeline,now,0),
            result=>result.Disposition==TriggerDisposition.Queued).Trigger.Id);
    }

    [Fact]
    public void PendingEntryAndExitRetainTheirOwnLookupKeys()
    {
        var geometry=NativeLaneFixture.WithInterfaces(42,
            [Curve(0,Vector3.Zero,new(100,0,0),[],[])]);
        var selected=Passage(10,20,[0],geometry);
        var other=Passage(10,30,[0],geometry);
        var entryKey=new MapObjectKey(MapObjectKind.Item,34);
        var exitKey=new MapObjectKey(MapObjectKind.Node,35);
        ComponentPassageContinuity Pending(RouteEdge edge,MapObjectKey key)
            =>new(edge.Id,42,edge.StartNodeUid,edge.EndNodeUid,false,ComponentContinuityKind.NeedsMapObjects,
                null,null,null,null,[],[],1,1,2,null,[],new MissingMapObjects([key],"test dependency"));

        var result=ComponentManeuverProjection.Build([selected],0,[Pending(selected,entryKey)],
            [Pending(selected,exitKey),Pending(other,new(MapObjectKind.Item,36))]);

        Assert.Empty(result.Actions);
        Assert.Equal([entryKey,exitKey],result.Issues.Select(issue=>Assert.Single(Assert.IsType<MissingMapObjects>(issue).Keys)));
        Assert.All(result.Unresolved,span=>Assert.Equal(new NavigationUnresolvedSpan(0,RouteGeometry.Length(selected))
            {NeedsMapObjects=true},span));
    }

    [Fact]
    public void SingleOutletEntranceDoesNotQueryTheIntentionallyOmittedReverseGroup()
    {
        var geometry=NativeLaneFixture.WithInterfaces(42,
            [Curve(0,Vector3.Zero,new(90,0,0),[2],[]),Curve(1,new(0,0,30),new(90,0,0),[2],[]),
             Curve(2,new(90,0,0),new(100,0,0),[],[0,1])]);
        var join=new RoadJoinPriority(10,[],[],8,"known main entrance");
        var main=Passage(10,20,[0,2],geometry,join);var side=Passage(11,20,[1,2],geometry,join);
        var index=ComponentContinuityIndex.Build(new([main,side]));var entry=index.ForEntry(main.Id)!;
        Assert.Equal(ComponentContinuityKind.Main,entry.Kind);Assert.Equal(1,entry.LegalExitCount);
        Assert.Null(index.ForExit(main.Id));Assert.Empty(index.Exits);
        var result=ComponentManeuverProjection.Build([main],0,[entry],index.Exits,main.LanePaths[0]);
        Assert.Empty(result.Actions);Assert.Empty(result.Issues);Assert.Empty(result.Unresolved);
    }

}
