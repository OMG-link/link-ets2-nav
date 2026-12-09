using System.Numerics;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class ComponentManeuverProjectionTests
{
    private static RouteEdge Edge(string id,float start=0,float end=100)=>new(id,1,2,[new(0,0,start),new(0,0,end)]);
    private static ComponentBoundary At(RouteEdge edge,double distance,Vector3 position)=>new(edge.Id,distance,position)
        {StartNodeUid=edge.StartNodeUid,EndNodeUid=edge.EndNodeUid,
            Interface=distance==0?ComponentBoundaryInterface.Start:distance==RouteGeometry.Length(edge)?ComponentBoundaryInterface.End:ComponentBoundaryInterface.None};
    private static PrefabLanePath Selected(RouteEdge edge)=>new(42,edge.StartNodeUid,edge.EndNodeUid,
        0,0,0,0,2,3,[0],edge.Points,RouteGeometry.Length(edge));
    private static ComponentPassageContinuity Fact(RouteEdge edge,ComponentContinuityKind kind,
        ComponentTurn? turn=null,bool main=false)
    {
        var action=At(edge,50,new(0,0,50));var end=At(edge,100,new(0,0,100));
        var fate=kind is ComponentContinuityKind.Hard or ComponentContinuityKind.Soft
            ?ComponentLaneFate.Dies:ComponentLaneFate.Continues;
        var lane=new ComponentLaneOutcome(0,0,fate,kind==ComponentContinuityKind.Hard,50,action,end,action,end,action,turn);
        return new(edge.Id,42,edge.StartNodeUid,edge.EndNodeUid,main,kind,action,end,null,null,
            [0],[0],2,3,1,turn,[lane]);
    }
    [Fact]
    public void SelectedLocalDeadLaneIsNotHiddenBySurvivingMainEntranceGroup()
    {
        var edge=Edge("prefab:2A:1:2");var turn=new ComponentTurn(NavigationSide.Left,ComponentTurnKind.Forward);
        var lane=new ComponentLaneOutcome(1,0,ComponentLaneFate.Dies,true,-20,
            At(edge,50,new(0,0,50)),At(edge,100,new(0,0,100)),At(edge,80,new(0,0,80)),
            At(edge,100,new(0,0,100)),null,turn){StructuralConstraintId="native-merge:42:3"};
        var fact=Fact(edge,ComponentContinuityKind.Main,main:true) with{Lanes=[lane]};
        var selected=new PrefabLanePath(42,1,2,1,0,1,0,2,1,[1,3],edge.Points,100);
        var action=Assert.Single(ComponentManeuverProjection.Build([edge],0,[fact],[],selected).Actions);
        Assert.Equal(ManeuverKind.KeepLeft,action.Kind);Assert.Equal(80,action.DistanceMeters);
        Assert.Equal(100,action.EndDistanceMeters);Assert.False(action.IsMainRoadContinuation);
    }
    [Fact]
    public void HardEntryUsesPrimitiveTurnAndOppositeTrafficSide()
    {
        var edge=Edge("prefab:2A:1:2");var fact=Fact(edge,ComponentContinuityKind.Hard,new(NavigationSide.Right,ComponentTurnKind.Turn));
        var result=ComponentManeuverProjection.Build([edge],0,[fact],[],Selected(edge));
        var action=Assert.Single(result.Actions);
        Assert.Equal(ManeuverKind.TurnRight,action.Kind);
        Assert.Equal("右转，注意左侧来车",action.ExecutionInstruction);
        Assert.Equal(100,action.EndDistanceMeters);
    }
    [Fact]
    public void SoftEntryUsesForwardWordsAndSeparatePhysicalLifetime()
    {
        var first=Edge("prefab:2A:1:2");var later=Edge("prefab:2B:2:3",100,500);
        var fact=Fact(first,ComponentContinuityKind.Soft,new(NavigationSide.Left,ComponentTurnKind.Back)) with
        {ActionPoint=At(later,50,new(0,0,150)),IntervalStart=At(first,100,new(0,0,100)),
            IntervalEnd=At(later,250,new(0,0,350)),LifecycleEnd=At(later,400,new(0,0,500))};
        var action=Assert.Single(ComponentManeuverProjection.Build([first,later],0,[fact],[],Selected(first)).Actions);
        Assert.Equal(ManeuverKind.KeepLeft,action.Kind);
        Assert.Equal("向左前方行驶",action.Instruction);
        Assert.Equal(150,action.DistanceMeters);
        Assert.Equal(500,action.EndDistanceMeters);
        Assert.Equal(new LaneActionInterval(100,350),action.ApproachInterval);
    }
    [Fact]
    public void SoftExitMapsItsUpstreamApproachInsteadOfSearchingOnlyAfterTheFork()
    {
        var approach=Edge("road:1");var fork=Edge("prefab:2A:1:2",100,200);
        var fact=Fact(fork,ComponentContinuityKind.Soft,new(NavigationSide.Right,ComponentTurnKind.Turn)) with
        {ActionPoint=At(approach,70,new(0,0,70)),IntervalStart=At(approach,0,Vector3.Zero),
            IntervalEnd=At(fork,0,new(0,0,100))};
        var action=Assert.Single(ComponentManeuverProjection.Build([approach,fork],1,[],[fact],Selected(fork)).Actions);
        Assert.Equal(70,action.DistanceMeters);
        Assert.Equal(200,action.EndDistanceMeters);
    }
    [Fact]
    public void RepeatedEdgeBindsTheCurrentVisitRatherThanTheFirstUidOccurrence()
    {
        var edge=Edge("prefab:2A:1:2");var loop=Edge("road:loop",100,0);
        var fact=Fact(edge,ComponentContinuityKind.Hard,new(NavigationSide.Left,ComponentTurnKind.Forward));
        var action=Assert.Single(ComponentManeuverProjection.Build([edge,loop,edge],2,[fact],[],Selected(edge)).Actions);
        Assert.Equal(250,action.DistanceMeters);Assert.Equal(300,action.EndDistanceMeters);
    }
    [Fact]
    public void NaturalEntryMergesWithoutATurnWhileNaturalExitSelectsUpstreamLanes()
    {
        var edge=Edge("prefab:2A:1:2");
        var entry=Fact(edge,ComponentContinuityKind.Natural) with{ExitOrders=[2]};
        var merge=Assert.Single(ComponentManeuverProjection.Build([edge],0,[entry],[]).Actions);
        Assert.Equal(ManeuverKind.Merge,merge.Kind);Assert.Equal(NavigationSide.None,NavigationManeuverDirections.Side(merge));
        Assert.Equal("汇入主路",merge.Instruction);Assert.Null(merge.ForkInstruction);
        Assert.Equal(50,merge.DistanceMeters);Assert.Equal(100,merge.EndDistanceMeters);
        var exit=entry with{EntryLaneCount=4,EntryOrders=[0,1],LegalExitCount=2,ExitTurnRadians=-.1};
        var other=exit with{ExitNodeUid=3,EntryOrders=[2,3],ExitTurnRadians=.1};
        edge=edge with{LanePaths=[new(42,1,2,0,0,0,0,4,2,[0],edge.Points,100),new(42,1,2,1,1,1,1,4,2,[1],edge.Points,100)]};
        var result=ComponentManeuverProjection.Build([edge],0,[],[exit,other]);
        Assert.Contains(result.Actions,a=>a.Instruction=="分岔口靠左，走左侧两车道");
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutletAdviceIncludesEveryReachableLaneWithoutChangingInheritedClassification(bool main)
    {
        var edge=Edge("prefab:2A:1:2");
        edge=edge with{LanePaths=[new(42,1,2,2,0,2,0,4,2,[0],edge.Points,100),
            new(42,1,2,3,1,3,1,4,2,[3],edge.Points,100)]};
        var fact=Fact(edge,main?ComponentContinuityKind.Main:ComponentContinuityKind.Natural,main:main) with
        {EntryLaneCount=4,EntryOrders=[2],LegalExitCount=2,ExitTurnRadians=.1,HasNaturalAlternative=main};
        var other=fact with{ExitNodeUid=3,EntryOrders=[0,1],ExitTurnRadians=-.1};
        foreach(var selected in edge.LanePaths)
        {
            var result=ComponentManeuverProjection.Build([edge],0,[],[fact,other],selected);
            var choice=Assert.Single(result.Actions);
            Assert.Equal("分岔口靠右，走右侧两车道",choice.Instruction);
            Assert.Equal(new[]{2,3},choice.ForkInstruction!.EntryOrders);
            Assert.Empty(result.Issues);
        }
        Assert.Equal(new[]{2},fact.EntryOrders);
        Assert.Equal(main?ComponentContinuityKind.Main:ComponentContinuityKind.Natural,fact.Kind);
    }
    [Fact]
    public void NaturalEntryWithoutAnOutletChoiceStillAnnouncesMerge()
    {
        var edge=Edge("prefab:2A:1:2");var fact=Fact(edge,ComponentContinuityKind.Natural) with{ExitOrders=[0,1,2]};
        Assert.Equal(ManeuverKind.Merge,Assert.Single(ComponentManeuverProjection.Build([edge],0,[fact],[],Selected(edge)).Actions).Kind);
    }
    [Fact]
    public void NaturalEntryWithAllLanesRetainedStillAnnouncesMerge()
    {
        var edge=Edge("prefab:2A:1:2");
        var fact=Fact(edge,ComponentContinuityKind.Natural) with{ExitOrders=[0,1,2],LegalExitCount=2};
        var action=Assert.Single(ComponentManeuverProjection.Build([edge],0,[fact],[],Selected(edge)).Actions);
        Assert.Equal(ManeuverKind.Merge,action.Kind);Assert.False(action.IsMainRoadContinuation);
        Assert.Equal("汇入主路",action.Instruction);
    }
    [Fact]
    public void MainMergeWithOnlyOneReachableOutletDoesNotBecomeAnOrdinalJunction()
    {
        var before=Edge("road",0,350);var merge=Edge("prefab:2A:1:2",350,390);
        var fact=Fact(merge,ComponentContinuityKind.Main,main:true) with{LegalExitCount=1};
        var passage=ComponentManeuverProjection.Build([before,merge],1,[fact],[]);
        Assert.Empty(passage.Actions);Assert.Empty(passage.Issues);
        var target=new NavigationManeuver("target",ManeuverKind.TurnRight,500,"in","out")
            {JunctionId="target",EndDistanceMeters=540,UseJunctionOrdinal=true};
        var plan=new LinkEts2Nav.Core.Guidance.NavigationEventPlanner().Build("s","r",DateTimeOffset.UtcNow,0,
            [..passage.Actions,target],true,false,false,new());
        Assert.Equal("两百米后，右转。",Assert.Single(plan.Triggers,t=>t.Id.EndsWith(":200")).Text);
        Assert.DoesNotContain(plan.Triggers,t=>t.Kind==LinkEts2Nav.Core.Guidance.SpeechTriggerKind.ActionAssist);
        var outlet=fact with{LegalExitCount=2};
        var side=outlet with{EdgeId="prefab:2A:1:3",ExitNodeUid=3,Kind=ComponentContinuityKind.Hard,
            Turn=new(NavigationSide.Right,ComponentTurnKind.Forward)};
        var fork=ComponentManeuverProjection.Build([before,merge],1,[outlet],[outlet,side]);
        Assert.Single(fork.Actions);
        var counted=new LinkEts2Nav.Core.Guidance.NavigationEventPlanner().Build("s","r",DateTimeOffset.UtcNow,0,
            [..fork.Actions,target],true,false,false,new());
        Assert.Equal("两百米后，在第二个路口右转。",Assert.Single(counted.Triggers,t=>t.Id.EndsWith(":200")).Text);
    }
    [Theory]
    [InlineData(ComponentContinuityKind.Hard)]
    [InlineData(ComponentContinuityKind.Soft)]
    public void AUniqueOutletDoesNotSuppressAnActualSideEntranceAction(ComponentContinuityKind kind)
    {
        var edge=Edge("prefab:2A:1:2");var fact=Fact(edge,kind,new(NavigationSide.Right,ComponentTurnKind.Forward));
        if(kind==ComponentContinuityKind.Soft)fact=fact with{IntervalStart=At(edge,0,Vector3.Zero),IntervalEnd=At(edge,100,new(0,0,100))};
        var action=Assert.Single(ComponentManeuverProjection.Build([edge],0,[fact],[],Selected(edge)).Actions);
        Assert.Equal(ManeuverKind.KeepRight,action.Kind);Assert.False(action.IsMainRoadContinuation);
    }
    [Fact]
    public void CollinearUnknownSideIsDiagnosedWithoutInventingATurnOrCallingItSingular()
    {
        var edge=Edge("prefab:2A:1:2");var fact=Fact(edge,ComponentContinuityKind.Hard,new(NavigationSide.None,ComponentTurnKind.Unknown));
        var result=ComponentManeuverProjection.Build([edge],0,[fact],[],Selected(edge));
        Assert.Empty(result.Actions);Assert.Single(result.Issues);Assert.Single(result.Unresolved);
    }
    [Fact]
    public void OppositeDirectionOfTheSameRoadIdCannotSupplyAnApproachBoundary()
    {
        var reverse=Edge("road:1") with{StartNodeUid=2,EndNodeUid=1};var fork=Edge("prefab:2A:1:2",100,200);
        var forward=reverse with{StartNodeUid=1,EndNodeUid=2};
        var fact=Fact(fork,ComponentContinuityKind.Soft,new(NavigationSide.Left,ComponentTurnKind.Forward)) with
        {ActionPoint=At(forward,70,new(0,0,70)),IntervalStart=At(forward,0,Vector3.Zero),IntervalEnd=At(fork,0,new(0,0,100))};
        var result=ComponentManeuverProjection.Build([reverse,fork],1,[],[fact]);
        Assert.Empty(result.Actions);Assert.Single(result.Unresolved);
    }
    [Fact]
    public void SharedConstraintBecomesOneSeriesButDistinctConstraintsInsideOnePrefabRemain()
    {
        var edge=Edge("prefab:2A:1:2");var first=Fact(edge,ComponentContinuityKind.Hard,new(NavigationSide.Left,ComponentTurnKind.Forward)) with{StructuralConstraintId="merge:2A:7"};
        var duplicate=first with{ActionPoint=At(edge,60,new(0,0,60))};
        var single=ComponentManeuverProjection.Build([edge],0,[first],[duplicate],Selected(edge));
        Assert.Single(single.Actions);Assert.Equal(50,single.Actions[0].DistanceMeters);
        var next=duplicate with{StructuralConstraintId="split:2A:9"};
        Assert.Equal(2,ComponentManeuverProjection.Build([edge],0,[first],[next],Selected(edge)).Actions.Count);
    }
    [Fact]
    public void SameStaticSoftEntranceIsRequiredOnlyWhenTheRouteLeavesItsSideOutlet()
    {
        var initial=Edge("prefab:2A:1:2");var road=Edge("road:1",100,200) with{StartNodeUid=2,EndNodeUid=3};
        var side=Edge("prefab:2B:3:4",200,300) with{StartNodeUid=3,EndNodeUid=4};
        var main=side with{Id="prefab:2B:3:5",EndNodeUid=5};
        var terminal=At(side,0,new(0,0,200));
        var lane=new ComponentLaneOutcome(0,0,ComponentLaneFate.Separates,false,100,
            At(initial,50,new(0,0,50)),At(initial,100,new(0,0,100)),terminal,terminal,At(road,0,new(0,0,100)),new(NavigationSide.Left,ComponentTurnKind.Forward));
        var fact=Fact(initial,ComponentContinuityKind.Soft,new(NavigationSide.Left,ComponentTurnKind.Forward)) with
        {ActionPoint=lane.SoftAction,LifecycleEnd=terminal,IntervalStart=lane.InitialExit,IntervalEnd=terminal,Lanes=[lane]};
        Assert.Empty(ComponentManeuverProjection.Build([initial,road,side],0,[fact],[],Selected(initial)).Actions);
        // The boundary node is common to both outgoing passages, but its typed
        // identity still names the static side outlet. Main selection requires
        // the same physical entry point, not pretending the side path was removed.
        Assert.Single(ComponentManeuverProjection.Build([initial,road,main],0,[fact],[],Selected(initial)).Actions);
        var loop=road with{Id="road:return",StartNodeUid=5,EndNodeUid=3,Points=[new(0,0,300),new(0,0,200)]};
        var laterSide=Assert.Single(ComponentManeuverProjection.Build([initial,road,main,loop,side],0,[fact],[],Selected(initial)).Actions);
        Assert.Equal(200,laterSide.EndDistanceMeters); // first terminal visit, not the later matching side edge
        Assert.Equal(ComponentContinuityKind.Soft,fact.Kind);
    }
}
