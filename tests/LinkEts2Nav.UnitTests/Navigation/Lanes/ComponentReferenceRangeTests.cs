using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Lanes")]
public sealed class ComponentReferenceRangeTests
{
    private static NativeLaneCurve Curve(int index,Vector3 start,Vector3 end,int[] next,int[] previous)
        =>new(index,start,end,end-start,end-start,next,previous);
    private static RouteEdge Passage(ulong prefab,ulong from,ulong to,int entry,int exit,int[] chain,
        NativeLaneGeometry geometry,int inputs=2,int outputs=2,RoadJoinPriority? priority=null)
    {
        var points=new List<Vector3>();var starts=new List<int>();
        foreach(int id in chain){starts.Add(points.Count);var c=geometry.Curves.Single(c=>c.Index==id);points.AddRange(Enumerable.Range(0,65).Select(i=>c.Position(i/64f)));}
        var path=new PrefabLanePath(prefab,from,to,entry,exit,entry,exit,inputs,outputs,chain,points,new LanePolyline(points).Length)
            {NativeGeometry=geometry,CurveStartPointIndices=starts};
        return new($"prefab:{prefab:X16}:{from}:{to}",from,to,points){LanePaths=[path],JoinPriority=priority??new(10,[],[],8,"fixture known main")};
    }
    private static (RouteEdge[] Graph,RouteEdge Side) Initial(bool twoMain=false)
    {
        var geometry=NativeLaneFixture.WithInterfaces(1,[Curve(0,Vector3.Zero,new(100,0,0),[],[]),
            Curve(1,new(0,0,4),new(100,0,4),[],[]),Curve(2,new(0,0,8),new(100,0,8),[],[])]);
        int count=twoMain?3:2;
        var main=Passage(1,10,30,0,0,[0],geometry,twoMain?2:1,count);
        if(twoMain)main=main with{LanePaths=[main.LanePaths[0],Passage(1,10,30,1,1,[1],geometry,2,count).LanePaths[0]]};
        int order=twoMain?2:1;
        var side=Passage(1,20,30,0,order,[order],geometry,1,count);
        var road=new RouteEdge("road:parallel",30,40,[new(100,0,0),new(150,0,0)]);
        return([main,side,road],side);
    }
    private static RouteEdge[] Ending(bool bothDie=false)
    {
        var a=bothDie?new Vector3(150,0,-3):new Vector3(150,0,0);
        var b=bothDie?new Vector3(150,0,3):new Vector3(150,0,4);
        var origin=new Vector3(250,0,0);var end=new Vector3(260,0,0);
        var first=new NativeLaneCurve(0,a,origin,new(100,0,bothDie?9:60),new(100,0,bothDie?9:60),[2],[]);
        var second=bothDie?new NativeLaneCurve(1,b,origin,new(196,0,-9),new(4,0,-9),[2],[]):Curve(1,b,origin,[2],[]);
        var geometry=NativeLaneFixture.WithInterfaces(2,[first,second,Curve(2,origin,end,[],[0,1])]);
        var point=Assert.Single(LaneContinuity.Analyze(geometry).Points);
        Assert.Equal(LaneContinuityRole.Dead,point.Branches.Single(b=>b.CurveIndex==0).Role);
        Assert.Equal(bothDie?LaneContinuityRole.Dead:LaneContinuityRole.Survivor,point.Branches.Single(b=>b.CurveIndex==1).Role);
        var edge=Passage(2,40,50,0,0,[0,2],geometry,2,1);
        return [edge with{LanePaths=[edge.LanePaths[0],Passage(2,40,50,1,0,[1,2],geometry,2,1).LanePaths[0]]}];
    }
    [Fact]
    public void ReferenceDeathEndsObservationAtItsNativeOriginRatherThanComponentEntrance()
    {
        var initial=Initial();var ending=Ending();var graph=initial.Graph.Concat(ending).ToArray();
        var side=ComponentContinuityIndex.Build(new(graph)).ForEntry(initial.Side.Id)!;
        Assert.Equal(ComponentContinuityKind.Natural,side.Kind);Assert.Null(side.Issue);
        var lane=Assert.Single(side.Lanes);
        double local=new LanePolyline(ending[0].LanePaths[0].Points).Along[ending[0].LanePaths[0].CurveStartPointIndices[1]];
        Assert.Equal(50+local,lane.TerminalDistanceFromExitMeters,6);
        Assert.True(lane.TerminalDistanceFromExitMeters>149); // The interface alone was only50m ahead.
        Assert.Equal(50,side.ActionPoint!.Position.X,3);Assert.Equal(100,side.LifecycleEnd!.Position.X,3);
    }
    [Fact]
    public void SideDeathAtTheSameNativeOriginIsStillARealSoftMerge()
    {
        var initial=Initial();var ending=Ending(bothDie:true);
        var side=ComponentContinuityIndex.Build(new(initial.Graph.Concat(ending).ToArray())).ForEntry(initial.Side.Id)!;
        Assert.Equal(ComponentContinuityKind.Soft,side.Kind);Assert.Null(side.Issue);
        var lane=Assert.Single(side.Lanes);Assert.Equal(ComponentLaneFate.Dies,lane.Fate);
        double mainEnd=new LanePolyline(ending[0].LanePaths[0].Points).Along[ending[0].LanePaths[0].CurveStartPointIndices[1]];
        double sideEnd=new LanePolyline(ending[0].LanePaths[1].Points).Along[ending[0].LanePaths[1].CurveStartPointIndices[1]];
        Assert.True(sideEnd>mainEnd); // Arc inequality must not lose their proven common origin.
        Assert.Equal(new Vector3(250,0,0),lane.Terminal!.Position);
        Assert.Equal(260,side.LifecycleEnd!.Position.X,3);
    }
    [Fact]
    public void OneSurvivingReferenceKeepsObservationAliveForALaterSideDeath()
    {
        var initial=Initial(twoMain:true);
        var b=NativeLaneFixture.WithInterfaces(2,[
            new(0,new(150,0,0),new(250,0,8),new(100,0,60),new(100,0,60),[3],[]),
            Curve(1,new(150,0,4),new(260,0,4),[],[]),
            Curve(2,new(150,0,8),new(250,0,8),[3],[]),Curve(3,new(250,0,8),new(260,0,8),[],[0,2])]);
        var before=Passage(2,40,50,0,0,[0,3],b,3,2);
        before=before with{LanePaths=[before.LanePaths[0],Passage(2,40,50,1,1,[1],b,3,2).LanePaths[0],Passage(2,40,50,2,0,[2,3],b,3,2).LanePaths[0]]};
        var road=new RouteEdge("road:after",50,60,[new(260,0,0),new(310,0,0)]);
        var c=NativeLaneFixture.WithInterfaces(3,[
            new(0,new(310,0,8),new(400,0,4),new(90,0,60),new(90,0,60),[2],[]),
            Curve(1,new(310,0,4),new(400,0,4),[2],[]),Curve(2,new(400,0,4),new(410,0,4),[],[0,1])]);
        var after=Passage(3,60,70,0,0,[0,2],c,2,1);
        after=after with{LanePaths=[after.LanePaths[0],Passage(3,60,70,1,0,[1,2],c,2,1).LanePaths[0]]};
        var side=ComponentContinuityIndex.Build(new(initial.Graph.Concat([before,road,after]).ToArray())).ForEntry(initial.Side.Id)!;
        Assert.Equal(ComponentContinuityKind.Soft,side.Kind);Assert.Null(side.Issue);
        Assert.Equal(400,Assert.Single(side.Lanes).Terminal!.Position.X,3);
        Assert.Equal(410,side.LifecycleEnd!.Position.X,3);
    }
    [Fact]
    public void SameOriginDoesNotExtendTheOriginalFiveHundredMetreHardLimit()
    {
        var initial=Initial();var ending=Ending(bothDie:true)[0];
        var main=ending.LanePaths[0];double local=new LanePolyline(main.Points).Along[main.CurveStartPointIndices[1]];
        double roadLength=499.9-local;var delta=new Vector3((float)(roadLength-50),0,0);
        var geometry=main.NativeGeometry! with{Curves=main.NativeGeometry!.Curves.Select(c=>c with{Start=c.Start+delta,End=c.End+delta}).ToArray()};
        ending=ending with{Points=ending.Points.Select(p=>p+delta).ToArray(),LanePaths=ending.LanePaths.Select(p=>p with
            {Points=p.Points.Select(q=>q+delta).ToArray(),NativeGeometry=geometry}).ToArray()};
        var road=initial.Graph[2] with{Points=[new(100,0,0),new((float)(100+roadLength),0,0)]};
        double sideEnd=RouteGeometry.Length(road)+new LanePolyline(ending.LanePaths[1].Points).Along[ending.LanePaths[1].CurveStartPointIndices[1]];
        Assert.True(sideEnd>500.1);
        var result=ComponentContinuityIndex.Build(new([initial.Graph[0],initial.Side,road,ending])).ForEntry(initial.Side.Id)!;
        Assert.Equal(ComponentContinuityKind.Natural,result.Kind);Assert.Null(result.Issue);
        var lane=Assert.Single(result.Lanes);Assert.Equal(ComponentLaneFate.Continues,lane.Fate);
        Assert.InRange(lane.TerminalDistanceFromExitMeters,499.89,499.91);
    }
    [Fact]
    public void ARealMissingAttachmentStillRequestsItsNativeLookupKey()
    {
        var initial=Initial();var missing=new MissingMapObjects([new(MapObjectKind.Node,40)],"unloaded next component");
        var side=ComponentContinuityIndex.Build(new(initial.Graph),_=>missing).ForEntry(initial.Side.Id)!;
        Assert.Equal(ComponentContinuityKind.NeedsMapObjects,side.Kind);
        Assert.Equal(missing.Keys,Assert.IsType<MissingMapObjects>(side.Issue).Keys);
    }

    [Theory]
    [InlineData("toll")]
    [InlineData("border")]
    [InlineData("roundabout")]
    [InlineData("pending")]
    [InlineData("junction")]
    public void TraceOnlyWaitsAtAnUnresolvedStructureItNeedsToEnter(string kind)
    {
        var initial=Initial();
        var ending=Ending(bothDie:true)[0];
        var dependency=new MissingMapObjects([new(MapObjectKind.Item,42)],"Missing roundabout joint.");
        var rings=new Dictionary<ulong,RoundaboutStructure>();
        if(kind=="roundabout")rings[2]=new("ring",[2],[],[],0,[]);
        var pending=new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>();
        if(kind is "pending" or "junction")pending[2]=[new(50,dependency)];
        if(kind=="junction")ending=ending with{Junction=new(2,2,1)};
        var structures=new LaneTraceStructures(new HashSet<ulong>(kind=="toll"?[2ul]:[]),
            new HashSet<ulong>(kind=="border"?[2ul]:[]),rings,pending);
        var fact=ComponentContinuityIndex.Build(new(initial.Graph.Append(ending).ToArray(),[],structures)).ForEntry(initial.Side.Id)!;
        if(kind=="pending")
        {
            Assert.Equal(ComponentContinuityKind.NeedsMapObjects,fact.Kind);
            Assert.Equal(dependency.Keys,Assert.IsType<MissingMapObjects>(fact.Issue).Keys);
        }
        else
        {
            Assert.Null(fact.Issue);
            var lane=Assert.Single(fact.Lanes);
            Assert.Equal(ComponentLaneFate.Continues,lane.Fate);
            Assert.Equal(50,lane.TerminalDistanceFromExitMeters);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PendingRoundaboutStopsPlanningUntilTheComponentIsClassified(bool isRoundabout)
    {
        var initial=Initial();
        var ending=Ending(bothDie:true)[0];
        var after=new RouteEdge("road:after",50,60,[new(260,0,0),new(950,0,0)]);
        var route=new RouteComponent([initial.Side,initial.Graph[2],ending,after],[(0,1),(1,2),(2,3),(3,4)],5);
        var sdk=RouteSnapshot.Parse([new(20,1000,60),new(30,900,50),new(40,850,40),
            new(50,690,30),new(60,0,0)],DateTimeOffset.UnixEpoch);
        var dependency=new MissingMapObjects([new(MapObjectKind.Item,42)],"Missing roundabout joint.");
        var window=new NearbyMapSnapshot(new(),[],[],[])
        {
            PrefabPaths=initial.Graph.Concat([ending,after]).ToArray(),
            PendingRoundabouts=new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>{{2,[new(50,dependency)]}}
        };
        window=window with{NativeGraph=new(window.PrefabPaths,[],window.TraceStructures())};
        var planner=new NavigationStructurePlanner();
        using var firstSource=new RoadPathSource(window);
        var first=planner.Build(route,sdk,window,firstSource,null,route.SourceNodeIndices);
        Assert.Equal(0,first.FirstPendingVisit);
        Assert.Empty(first.Actions);
        Assert.Equal([0],first.RebuiltVisits);
        Assert.Equal(dependency.Keys,Assert.Single(first.Dependencies).Issue.Keys);
        Assert.Equal(dependency.Keys,Assert.IsType<MissingMapObjects>(Assert.Single(firstSource.MapIssues)).Keys);

        // Use the confirmed structure as the boundary evidence for the trace.
        // This fixture does not supply a navigable roundabout visit on its SDK route.
        var ready=window with{PendingRoundabouts=new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>()};
        var rings=isRoundabout?new Dictionary<ulong,RoundaboutStructure>{{2,new("ring",[2],[],[],0,[])}}:[];
        var laneGraph=new NativeLaneGraph(ready.PrefabPaths,[],new(new HashSet<ulong>(),new HashSet<ulong>(),
            rings,ready.PendingRoundabouts));
        ready=ready with{NativeGraph=laneGraph};
        using var source=new RoadPathSource(ready);
        var resumed=planner.Build(route,sdk,ready,source,null,route.SourceNodeIndices,previous:first,firstChangedVisit:2);
        var fresh=new NavigationStructurePlanner().Build(route,sdk,ready,source,null,route.SourceNodeIndices);
        Assert.Equal(fresh.Actions,resumed.Actions);
        Assert.Null(resumed.FirstPendingVisit);
        Assert.Contains(resumed.Actions,action=>action.Kind==ManeuverKind.Destination);
    }

    [Theory]
    [InlineData(ManeuverKind.ApproachTollGate)]
    [InlineData(ManeuverKind.ApproachBorderStation)]
    [InlineData(ManeuverKind.EnterRoundabout)]
    public void AWaitingMergePreventsConstructionOfLaterSpecialAndOrdinaryActions(ManeuverKind specialKind)
    {
        var initial=Initial();
        var ending=Ending(bothDie:true)[0];
        var special=new RouteEdge("prefab:0000000000000003:0:1",50,60,[new(260,0,0),new(360,0,0)]);
        var approach=new RouteEdge("road:to-junction",60,70,[new(360,0,0),new(960,0,0)]);
        var left=new RouteEdge("prefab:0000000000000004:0:1",70,80,[new(960,0,0),new(1000,0,0),new(1000,0,-40)])
            {Junction=new(2,2,1),NativeEntryTangent=Vector3.UnitX,NativeExitTangent=-Vector3.UnitZ};
        var through=new RouteEdge("prefab:0000000000000004:0:2",70,90,[new(960,0,0),new(1040,0,0)])
            {Junction=left.Junction,NativeEntryTangent=Vector3.UnitX,NativeExitTangent=Vector3.UnitX};
        var route=new RouteComponent([initial.Side,initial.Graph[2],ending,special,approach,left],
            [(0,1),(1,2),(2,3),(3,4),(4,5),(5,6)],7);
        var sdk=RouteSnapshot.Parse([new(20,1100,60),new(30,1000,50),new(40,950,40),new(50,840,30),
            new(60,740,25),new(70,140,10),new(80,0,0)],DateTimeOffset.UnixEpoch);
        var dependency=new MissingMapObjects([new(MapObjectKind.Item,42)],"Missing roundabout joint.");
        var rings=new Dictionary<ulong,RoundaboutStructure>();
        if(specialKind==ManeuverKind.EnterRoundabout)
            rings[3]=new("later-ring",[3],[],[],1,[])
            {
                RingLength=100,EntryPorts=[new(50,new(260,0,0)){Bearing=0}],
                ExitPorts=[new(60,new(360,0,0)){Bearing=1,
                    DepartureBranches=[new(new(3,0),new(350,0,0))]}]
            };
        var waiting=new NearbyMapSnapshot(new(),[],[],[])
        {
            PrefabPaths=[..initial.Graph,ending,special,approach,left,through],
            PendingRoundabouts=new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>{{2,[new(50,dependency)]}},
            TollStations=new HashSet<ulong>(specialKind==ManeuverKind.ApproachTollGate?[3ul]:[]),
            BorderStations=new HashSet<ulong>(specialKind==ManeuverKind.ApproachBorderStation?[3ul]:[]),
            RoadStructures=rings
        };
        waiting=waiting with{NativeGraph=new(waiting.PrefabPaths,[],waiting.TraceStructures())};
        var built=new List<(int Visit,ManeuverKind Kind)>();
        void ObserveConstruction(int visit,NavigationManeuver action)=>built.Add((visit,action.Kind));
        var planner=new NavigationStructurePlanner(actionConstructed:ObserveConstruction);
        using var partialSource=new RoadPathSource(waiting);
        var starts=RouteGeometry.Stations(route);
        if(specialKind==ManeuverKind.EnterRoundabout)
        {
            var range=Assert.Single(RoundaboutRoutePlanner.Build(route,rings,route.SourceNodeIndices,0,null,
                deferActions:true,actionConstructed:ObserveConstruction));
            Assert.Equal(3,range.StartVisitIndex);
            Assert.Empty(range.Actions);
        }
        else
        {
            var range=Assert.Single(specialKind==ManeuverKind.ApproachTollGate
                ?TollStationRoutePlanner.Build(route,sdk,waiting.TollStations,[],partialSource,route.SourceNodeIndices,0,starts)
                :BorderStationRoutePlanner.Build(route,sdk,waiting.BorderStations,partialSource,route.SourceNodeIndices,0,starts));
            Assert.Equal(3,range.Range.StartVisitIndex);
            Assert.Null(range.Action);
        }
        var partial=planner.Build(route,sdk,waiting,partialSource,null,route.SourceNodeIndices);
        Assert.Equal(0,partial.FirstPendingVisit);
        Assert.Equal(dependency.Keys,Assert.Single(partial.Dependencies).Issue.Keys);
        Assert.Empty(built);
        Assert.Empty(partial.Actions);

        var ready=waiting with{PendingRoundabouts=new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>()};
        ready=ready with{NativeGraph=new(ready.PrefabPaths,[],ready.TraceStructures())};
        using var readySource=new RoadPathSource(ready);
        var resumed=planner.Build(route,sdk,ready,readySource,null,route.SourceNodeIndices,previous:partial,firstChangedVisit:2);
        Assert.Null(resumed.FirstPendingVisit);
        (int Visit,ManeuverKind Kind)[] expected=specialKind==ManeuverKind.EnterRoundabout
            ?[(0,ManeuverKind.KeepRight),(3,specialKind),(3,ManeuverKind.ExitRoundabout),(5,ManeuverKind.TurnLeft)]
            :[(0,ManeuverKind.KeepRight),(3,specialKind),(5,ManeuverKind.TurnLeft)];
        Assert.Equal(expected,built);
        Assert.Single(resumed.Actions,action=>action.Kind==specialKind);
    }

    [Fact]
    public void ASharedRoadNodeKeepsTheSlotWhenTheRoadLookShiftsItsCenter()
    {
        var initial=Initial();
        var first=initial.Graph[2];
        var second=new RouteEdge("road:shifted",40,45,[new(150,0,3),new(180,0,3)]);
        var before=Ending()[0];
        var shift=new Vector3(30,0,3);
        var terminal=before with
        {
            StartNodeUid=45,Points=before.Points.Select(point=>point+shift).ToArray(),
            LanePaths=before.LanePaths.Select(path=>path with{EntryNodeUid=45,Points=path.Points.Select(point=>point+shift).ToArray()}).ToArray()
        };
        static RoadLaneTracePort[] Ports(float start,float end,float lateral) =>
            [new(0,new(start,0,lateral),new(end,0,lateral)),new(1,new(start,0,lateral+4),new(end,0,lateral+4))];
        var structures=new LaneTraceStructures(new HashSet<ulong>{2},new HashSet<ulong>(),
            new Dictionary<ulong,RoundaboutStructure>(),new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>());
        var graph=new NativeLaneGraph(initial.Graph.Concat([second,terminal]).ToArray(),[],structures,
            road=>road.Id==first.Id?Ports(100,150,0):road.Id==second.Id?Ports(150,180,3):null);
        var lane=Assert.Single(ComponentContinuityIndex.Build(graph).ForEntry(initial.Side.Id)!.Lanes);
        Assert.Equal(ComponentLaneFate.Continues,lane.Fate);
        Assert.Equal(terminal.Id,lane.Terminal?.EdgeId);
        Assert.Equal(80,lane.TerminalDistanceFromExitMeters);
    }
#if DEBUG
    [Fact]
    public void InvalidNativeReferenceFailsWhenFirstEncountered()
    {
        var initial=Initial(twoMain:true);var a=new Vector3(250,0,0);
        // Constructed partial native topology: the merge names branch4, but
        // branch4 lacks its reciprocal successor. This is producer error data,
        // not a complete valid PPD or evidence from a recorded player route.
        var b=NativeLaneFixture.WithInterfaces(2,[Curve(0,new(150,0,0),a,[3],[]),
            Curve(1,new(150,0,4),new(260,0,4),[],[]),Curve(2,new(150,0,8),new(260,0,8),[],[]),
            Curve(3,a,new(260,0,0),[],[0,4]),Curve(4,new(150,0,-4),a,[],[])]);
        var middle=Passage(2,40,50,0,0,[0,3],b,3,3);
        middle=middle with{LanePaths=[middle.LanePaths[0],Passage(2,40,50,1,1,[1],b,3,3).LanePaths[0],
            Passage(2,40,50,2,2,[2],b,3,3).LanePaths[0]]};
        var graph=new NativeLaneGraph(initial.Graph.Append(middle).ToArray());
        var exception=Assert.Throws<NavigationContractException>(()=>ComponentContinuityIndex.Build(graph));
        Assert.Contains("not reciprocal",exception.Message);
    }
#endif
    [Fact]
    public void LastConfirmedReferenceDeathDefinesTheRangeWhenAllReferencesEnd()
    {
        var initial=Initial(twoMain:true);var a=new Vector3(210,0,8);var b=new Vector3(250,0,8);
        var geometry=NativeLaneFixture.WithInterfaces(2,[
            new(0,new(150,0,0),a,new(60,0,36),new(60,0,36),[3],[]),
            new(1,new(150,0,4),b,new(100,0,60),new(100,0,60),[5],[]),
            Curve(2,new(150,0,8),a,[3],[]),Curve(3,a,b,[5],[0,2]),Curve(5,b,new(260,0,8),[],[1,3])]);
        var after=Passage(2,40,50,0,0,[0,3,5],geometry,3,1);
        after=after with{LanePaths=[after.LanePaths[0],Passage(2,40,50,1,0,[1,5],geometry,3,1).LanePaths[0],
            Passage(2,40,50,2,0,[2,3,5],geometry,3,1).LanePaths[0]]};
        double End(PrefabLanePath p)=>50+new LanePolyline(p.Points).Along[p.CurveStartPointIndices[1]];
        Assert.True(End(after.LanePaths[1])>End(after.LanePaths[0])+30);
        var side=ComponentContinuityIndex.Build(new(initial.Graph.Concat([after]).ToArray())).ForEntry(initial.Side.Id)!;
        Assert.Equal(ComponentContinuityKind.Natural,side.Kind);Assert.Null(side.Issue);
        Assert.Equal(End(after.LanePaths[1]),Assert.Single(side.Lanes).TerminalDistanceFromExitMeters,6);
    }
    [Fact]
    public void ReferenceUsesItsOwnLengthWithoutProjectingOntoAnUnrelatedParallelLane()
    {
        var initial=Initial();var first=initial.Graph[0];var geometry=first.LanePaths[0].NativeGeometry!;
        var third=Passage(1,22,30,0,2,[2],geometry,1,3);
        var b=NativeLaneFixture.WithInterfaces(2,[
            new(0,new(150,0,0),new(250,0,8),new(100,0,60),new(100,0,60),[3],[]),
            Curve(1,new(150,0,4),new(260,0,4),[],[]),
            Curve(2,new(150,0,8),new(250,0,8),[3],[]),Curve(3,new(250,0,8),new(260,0,8),[],[0,2])]);
        var after=Passage(2,40,50,0,0,[0,3],b,3,2);
        after=after with{LanePaths=[after.LanePaths[0],Passage(2,40,50,1,1,[1],b,3,2).LanePaths[0],
            Passage(2,40,50,2,0,[2,3],b,3,2).LanePaths[0]]};
        Assert.DoesNotContain(3,after.LanePaths[1].CurveIndices);
        var graph=initial.Graph.Select(e=>e with{LanePaths=e.LanePaths.Select(p=>p with{ExitLaneCount=3}).ToArray()})
            .Concat([third,after]).ToArray();
        var side=ComponentContinuityIndex.Build(new(graph)).ForEntry(initial.Side.Id)!;
        double referenceEnd=50+new LanePolyline(after.LanePaths[0].Points).Along[after.LanePaths[0].CurveStartPointIndices[1]];
        Assert.Equal(ComponentContinuityKind.Natural,side.Kind);Assert.Null(side.Issue);
        Assert.Equal(referenceEnd,Assert.Single(side.Lanes).TerminalDistanceFromExitMeters,6);
    }
    [Fact]
    public void EarlierGeometricVisitCannotReplaceTheNativeDeathVisit()
    {
        var initial=Initial();var origin=new Vector3(250,0,0);
        var b=NativeLaneFixture.WithInterfaces(2,[
            Curve(0,new(150,0,0),origin,[1],[]),Curve(1,origin,new(200,0,30),[2],[0]),
            Curve(2,new(200,0,30),origin,[4],[1]),Curve(3,new(150,0,4),origin,[4],[]),
            Curve(4,origin,new(260,0,0),[],[2,3])]);
        var after=Passage(2,40,50,0,0,[0,1,2,4],b,2,1);
        after=after with{LanePaths=[after.LanePaths[0],Passage(2,40,50,1,0,[3,4],b,2,1).LanePaths[0]]};
        var side=ComponentContinuityIndex.Build(new(initial.Graph.Concat([after]).ToArray())).ForEntry(initial.Side.Id)!;
        var path=after.LanePaths[0];var line=new LanePolyline(path.Points);
        double actual=line.Along[path.CurveStartPointIndices[3]];
        Assert.True(actual>line.Project(origin).Along+100);
        Assert.Equal(ComponentContinuityKind.Natural,side.Kind);Assert.Null(side.Issue);
        Assert.Equal(50+actual,Assert.Single(side.Lanes).TerminalDistanceFromExitMeters,6);
    }
    [Fact]
    public void NoReferenceAtTheInitialComponentDoesNotBecomeNatural()
    {
        var end=Ending()[0];
        var main=end with{Id="prefab:0000000000000002:10:50",StartNodeUid=10,LanePaths=[end.LanePaths[0] with{EntryNodeUid=10,EntryLaneCount=1}]};
        var side=end with{Id="prefab:0000000000000002:20:50",StartNodeUid=20,LanePaths=[end.LanePaths[1] with{EntryNodeUid=20,EntryOrder=0,EntryLaneCount=1}]};
        var fact=ComponentContinuityIndex.Build(new([main,side])).ForEntry(side.Id)!;
        Assert.Equal(ComponentContinuityKind.Unknown,fact.Kind);
        Assert.Contains("Mainline eligibility was lost",fact.Issue!.Reason);
    }
}
