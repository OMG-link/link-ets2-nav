using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group","Maneuvers")]
public sealed class BorderStationRouteTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UnixEpoch.AddDays(1);
    private static RouteEdge Road(ulong uid,ulong from,ulong to,float start,float length)
        =>new(uid.ToString("X16"),from,to,[new(start,0,0),new(start+length,0,0)]);
    private static RouteComponent Route(params RouteEdge[] edges)
        =>new([..edges],edges.Select((_,i)=>(i,i+1)).ToList(),edges.Length+1);
    private static RouteSnapshot Sdk(params ulong[] nodes)
        =>RouteSnapshot.Parse(nodes.Select((uid,i)=>new RouteNode(uid,(nodes.Length-i-1)*200,20)),Now);

    [Theory]
    [InlineData(200.56,1)]
    [InlineData(226.9,1)]
    [InlineData(500,1)]
    [InlineData(501,2)]
    public void TheExistingRouteStationsDetermineWhetherTwoAreasShareAnAction(float gap,int expected)
    {
        var route=Route(Road(11,1,2,0,800),Road(12,2,3,800,100),Road(13,3,4,900,gap),
            Road(14,4,5,900+gap,100));
        var sdk=Sdk(1,2,3,4,5);
        var snapshot=new NearbyMapSnapshot(new(),[],[],[]){PrefabPaths=[..route],BorderStations=new HashSet<ulong>{12,14}};
        using var paths=new RoadPathSource(snapshot);
        var result=new NavigationStructurePlanner().Build(route,sdk,snapshot,paths,null,route.SourceNodeIndices);
        var actions=result.Actions.Where(action=>action.Kind==ManeuverKind.ApproachBorderStation).ToArray();
        Assert.Equal(expected,actions.Length);
        Assert.Equal(800,actions[0].DistanceMeters);
        Assert.Equal(expected==1?1000+gap:900,actions[0].EndDistanceMeters!.Value,2);
        Assert.Contains(result.Actions,action=>action.Kind==ManeuverKind.Destination);
    }

    [Fact]
    public void ThreeAreasWaitForStockMapEvidenceAndPublishTheSameCompleteRange()
    {
        var before=Road(11,1,2,0,900);
        var first=Road(12,2,3,900,100);
        var gap=Road(13,3,4,1000,230);
        var second=Road(14,4,5,1230,100);
        var otherGap=Road(15,5,6,1330,500);
        var third=Road(16,6,7,1830,100);
        var sdk=Sdk(1,2,3,4,5,6,7);
        var completed=Route(before,first,gap,second,otherGap,third);
        var issue=new MissingMapObjects([new(MapObjectKind.Item,16)],"The upcoming border passage is loading.");
        var ready=new NearbyMapSnapshot(new(),[],[],[]){PrefabPaths=[..completed],BorderStations=new HashSet<ulong>{12,14,16}};
        var waiting=ready with{PrefabPaths=[before,first,gap,second,otherGap],MissingConnection=_=>issue};
        using var partialPaths=new RoadPathSource(waiting,confirmInOrder:true);
        var prefix=Assert.Single(partialPaths.GetRouteComponents(sdk, 0));
        var planner=new NavigationStructurePlanner();
        var partial=planner.Build(prefix,sdk,waiting,partialPaths,null,prefix.SourceNodeIndices);
        Assert.Equal(1,partial.FirstPendingVisit);
        Assert.Equal(900,partial.ActionConfirmedUntil);
        Assert.Equal(issue.Keys,Assert.Single(partial.Dependencies).Issue.Keys);
        Assert.DoesNotContain(partial.Actions,a=>a.Kind==ManeuverKind.ApproachBorderStation);
        using var completePaths=new RoadPathSource(ready);
        var result=planner.Build(completed,sdk,ready,completePaths,null,completed.SourceNodeIndices,previous:partial,firstChangedVisit:5);
        var fresh=new NavigationStructurePlanner().Build(completed,sdk,ready,completePaths,null,completed.SourceNodeIndices);
        Assert.Equal(fresh.Actions,result.Actions);
        Assert.Equal(1930,Assert.Single(result.Actions,a=>a.Kind==ManeuverKind.ApproachBorderStation).EndDistanceMeters);
    }

    [Fact]
    public void StartingInsideKeepsTheExitBoundaryWithoutSpeakingAnArrival()
    {
        var route=Route(Road(11,1,2,0,200),Road(12,2,3,200,700),Road(13,3,4,900,80));
        var sdk=Sdk(1,2,3,4);
        var snapshot=new NearbyMapSnapshot(new(),[],[],[]){PrefabPaths=[..route],BorderStations=new HashSet<ulong>{11,13}};
        using var paths=new RoadPathSource(snapshot);
        var result=new NavigationStructurePlanner().Build(route,sdk,snapshot,paths,null,route.SourceNodeIndices);
        Assert.True(result.SpecialRanges[0].StartsInside);
        Assert.Equal(200,result.SpecialRanges[0].Range.EndMeters);
        Assert.Null(result.SpecialRanges[0].Action);
        var next=Assert.Single(result.Actions,a=>a.Kind==ManeuverKind.ApproachBorderStation);
        Assert.Equal(900,next.DistanceMeters);
    }

    [Fact]
    public void ALongLoopSeparatesTwoVisitsToTheSameNativeBorderArea()
    {
        var entry=Road(11,1,2,0,800);
        var border=Road(12,2,3,800,100);
        var loop=new RouteEdge("000000000000000D",3,2,[new(900,0,0),new(900,0,300),new(800,0,300),new(800,0,0)]);
        var route=Route(entry,border,loop,border);
        var sdk=Sdk(1,2,3,2,3);
        var snapshot=new NearbyMapSnapshot(new(),[],[],[]){PrefabPaths=[entry,border,loop],BorderStations=new HashSet<ulong>{12}};
        using var paths=new RoadPathSource(snapshot);
        var state=NavigationRouteState.Empty.Accept(sdk);
        var tracker=new SdkPassageIdentity();
        var plan=new NavigationStructurePlanner().Build(route,sdk,snapshot,paths,null,route.SourceNodeIndices);
        var visits=plan.SpecialRanges;
        Assert.Equal(2,visits.Count);
        var first=tracker.Update(route,1,state);
        var later=tracker.Update(route,3,state.Accept(Sdk(2,3)));
        var a=SpecialStructureRouteRanges.BindPassage(visits[0].Action!,first,1);
        var b=SpecialStructureRouteRanges.BindPassage(visits[1].Action!,later,3);
        Assert.NotEqual(a.Id,b.Id);
        Assert.Equal(first[3],later[3]);
    }

    [Fact]
    public void BorderEntryHasItsOwnStagesAndOnlyThePrecedingActionCanCombine()
    {
        var route=Route(Road(11,1,2,0,750),Road(12,2,3,750,100),Road(13,3,4,850,600));
        var sdk=Sdk(1,2,3,4);
        var snapshot=new NearbyMapSnapshot(new(),[],[],[]){PrefabPaths=[..route],BorderStations=new HashSet<ulong>{12}};
        using var paths=new RoadPathSource(snapshot);
        var structure=new NavigationStructurePlanner().Build(route,sdk,snapshot,paths,null,route.SourceNodeIndices);
        var border=Assert.Single(structure.Actions,a=>a.Kind==ManeuverKind.ApproachBorderStation);
        var turn=new NavigationManeuver("before",ManeuverKind.TurnLeft,700,"left","exit"){EndDistanceMeters=720,JunctionId="before"};
        var after=new NavigationManeuver("after",ManeuverKind.TurnRight,890,"turn","exit"){EndDistanceMeters=910,JunctionId="after"};
        var plan=new NavigationEventPlanner().Build("s",Now,0,[turn,border,after],true,false,false,new(),
            confirmedRouteEndAlong:1450,routeEndKnown:true);
        var actions=plan.ActionPlanning;
        var entry=Assert.Single(actions,a=>a.Kind==ManeuverKind.ApproachBorderStation);
        Assert.Null(entry.JunctionOrdinal);
        Assert.Equal(NavigationPrompts.BorderApproachText,Assert.Single(plan.Triggers,
            t=>t.EventId==entry.EventId&&t.Kind==SpeechTriggerKind.Execution).Text);
        Assert.Contains(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&t.Text.Contains("然后五十米到达边检站"));
        Assert.Contains(NavigationPrompts.AtDistance(ManeuverKind.ApproachBorderStation,500) + "。",
            LinkEts2Nav.Speech.SpeechPack.DefaultTexts());
        var next=Assert.Single(actions,a=>a.Kind==ManeuverKind.TurnRight);
        Assert.Equal(850,next.FirstAlong);
        Assert.True(next.RequiresCrossing);
    }
}
