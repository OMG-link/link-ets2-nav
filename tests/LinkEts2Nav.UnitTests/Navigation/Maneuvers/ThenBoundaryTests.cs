using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class ThenBoundaryTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    private static NavigationManeuver First(double end)=>new("first",ManeuverKind.KeepRight,100,"a","b")
        {JunctionId="first",EndDistanceMeters=end};
    private static NavigationManeuver Next(double distance)=>new("next",ManeuverKind.KeepRight,distance,"c","d")
        {JunctionId="next",EndDistanceMeters=distance+50};
    private static SpeechTrigger Execution(GuidanceSourcePlan plan)
        =>Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&t.EventId.StartsWith("first@"));
    private static GuidanceSourcePlan Plan(double end,double next)
        =>new NavigationEventPlanner().Build("s","r",Now,0,[First(end),Next(next)],true,false,false,new());

    [Fact]
    public void EarlyExecutionUsesRealEndForEligibilityButRealActionGapForSpokenDistance()
    {
        var plan=Plan(200.174428606,282.274874294);
        Assert.Equal("向右前方行驶，然后一百八十米向右前方行驶。",Execution(plan).Text);
        Assert.Equal(200.174428606,Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Overview&&t.EventId.StartsWith("next@")).AlongMeters);
    }
    [Theory]
    [InlineData(100.1,false)]
    [InlineData(100,false)]
    [InlineData(99.9,true)]
    public void ThresholdUsesThePhysicalExit(double available,bool joined)
        =>Assert.Equal(joined,Execution(Plan(250,250+available)).Text.Contains("然后"));

    [Theory]
    [InlineData(99.9, "向右前方行驶，然后一百九十米向右前方行驶。")]
    [InlineData(100, "向右前方行驶。")]
    public void LateDiscoveryRetainsItsFirstBriefingButCannotBridgeADistantExit(double afterExit, string expected)
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();
        planner.Build("s","r",Now,0,[First(200)],true,false,false,scheduler);
        // Refinement discovers the following decision after its predecessor's end.
        var plan=planner.Build("s","r",Now.AddSeconds(1),220,
            [First(200) with{DistanceMeters=-120,EndDistanceMeters=-20},Next(200 + afterExit - 220)],
            true,false,false,scheduler);
        Assert.Equal(220,Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Overview&&t.EventId.StartsWith("next@")).AlongMeters);
        Assert.Equal(expected, Execution(plan).Text);
    }

    private static NavigationManeuver Turn(string id,ManeuverKind kind,double along,double end)
        =>new(id,kind,along,id+"-in",id+"-out"){JunctionId=id,EndDistanceMeters=end};

    [Fact]
    public void FollowingActionEvidenceFinishesTheWholePlanBeforeTheFollowingPlanIsFinished()
    {
        var a=Turn("a",ManeuverKind.KeepLeft,40,70);
        var b=Turn("b",ManeuverKind.TurnLeft,160,190);
        var c=Turn("c",ManeuverKind.TurnRight,240,265);
        var d=Turn("d",ManeuverKind.KeepRight,300,325);
        var destination=Turn("goal",ManeuverKind.Destination,450,450);
        var planner=new NavigationEventPlanner();
        var scheduler=new SpeechTriggerScheduler();
        var timeline=new GuidanceTimeline();
        GuidanceSourcePlan Build(NavigationManeuver[] actions,double pending)
        {
            var plan=planner.Build("s","r",Now,0,actions,true,false,false,scheduler,"road",
                unresolvedSpans:[new(pending,pending+15){NeedsMapObjects=true}],confirmedRouteEndAlong:450,routeEndKnown:true);
            timeline.Publish(plan);
            return plan;
        }

        var pendingC=Build([a,b,d,destination],240);
        Assert.Contains(pendingC.Triggers,trigger=>trigger.EventId.StartsWith("a@"));
        Assert.Equal(NavigationBriefingReason.WaitingForCombination,
            Assert.Single(pendingC.ActionPlanning,action=>action.EventId.StartsWith("b@")).Reason);
        Assert.All(pendingC.Triggers,trigger=>Assert.StartsWith("a@",trigger.EventId));
        Assert.All(scheduler.PreparationPoints(timeline,Now),point=>Assert.StartsWith("a@",point.Trigger.EventId));
        Assert.DoesNotContain(pendingC.Triggers,trigger=>trigger.Text.Contains(NavigationPrompts.Action(d.Kind)));

        var pendingD=Build([a,b,c,destination],300);
        var execution=Assert.Single(pendingD.Triggers,trigger=>trigger.EventId.StartsWith("b@")&&trigger.Kind==SpeechTriggerKind.Execution);
        Assert.Equal(NavigationPrompts.Then(NavigationPrompts.Execute(b.Kind),c.Kind,80,null),execution.Text);
        Assert.Equal(NavigationBriefingReason.WaitingForCombination,
            Assert.Single(pendingD.ActionPlanning,action=>action.EventId.StartsWith("c@")).Reason);
        Assert.DoesNotContain(pendingD.Triggers,trigger=>trigger.EventId.StartsWith("c@")||trigger.EventId.StartsWith("goal@"));
        Assert.Contains(scheduler.PreparationPoints(timeline,Now),point=>point.Trigger.Id==execution.Id);

        var allReady=planner.Build("s","r",Now,0,[a,b,c,d,destination],true,false,false,scheduler,"road",
            confirmedRouteEndAlong:450,routeEndKnown:true);
        Assert.Equal(execution.Text,Assert.Single(allReady.Triggers,trigger=>trigger.Id==execution.Id).Text);
        Assert.Contains(allReady.Triggers,trigger=>trigger.EventId.StartsWith("c@")&&trigger.Kind==SpeechTriggerKind.Execution);
        Assert.Contains(allReady.Triggers,trigger=>trigger.EventId.StartsWith("goal@"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContinueFinalizesAWaitingPlanFromOnlyNewEvidence(bool nextActionPublished)
    {
        var a=Turn("a",ManeuverKind.TurnRight,200,220) with{UseJunctionOrdinal=true};
        var straight=Turn("straight",ManeuverKind.Straight,130,140) with{StraightExitSides=NavigationSide.Right};
        var b=Turn("b",ManeuverKind.TurnLeft,340,360);
        var c=Turn("c",ManeuverKind.TurnRight,410,425);
        var planner=new NavigationEventPlanner();
        var scheduler=new SpeechTriggerScheduler();
        var initial=planner.Build("session","route",Now,0,[straight,a,b],true,false,false,scheduler,"frame",
            sdkRouteGeneration:1,confirmedRouteEndAlong:390);
        var original=Assert.Single(initial.Sequences,sequence=>sequence.Id.StartsWith("a@")&&!sequence.Id.Contains(":through:"));
        var assist=Assert.Single(initial.Sequences,sequence=>sequence.Id.Contains(":through:"));
        Assert.Equal(NavigationBriefingReason.WaitingForCombination,
            Assert.Single(initial.ActionPlanning,action=>action.EventId.StartsWith("b@")).Reason);

        GuidanceSourcePlan Continue(NavigationManeuver[] delta,double end)
            =>planner.Continue("session","route",Now,0,delta,true,false,scheduler,"frame",null,null,1,[],[],end,false);
        var shorter=Continue([],115);
        Assert.Empty(planner.RebuiltSpeechActionIds);
        Assert.Same(original,Assert.Single(shorter.Sequences,sequence=>sequence.Id==original.Id));
        Assert.Same(assist,Assert.Single(shorter.Sequences,sequence=>sequence.Id==assist.Id));
        var stillWaiting=Continue([],450);
        Assert.DoesNotContain(stillWaiting.Events,item=>item.Id.StartsWith("b@"));

        var ready=nextActionPublished?Continue([c],425):Continue([],460);
        Assert.Same(original,Assert.Single(ready.Sequences,sequence=>sequence.Id==original.Id));
        Assert.Same(assist,Assert.Single(ready.Sequences,sequence=>sequence.Id==assist.Id));
        var execution=Assert.Single(ready.Triggers,trigger=>trigger.EventId.StartsWith("b@")&&trigger.Kind==SpeechTriggerKind.Execution);
        string single=NavigationPrompts.Execute(b.Kind);
        Assert.Equal(nextActionPublished?NavigationPrompts.Then(single,c.Kind,70):single,execution.Text);
        Assert.StartsWith("b@",Assert.Single(planner.RebuiltSpeechActionIds));
    }

    [Fact]
    public void AReadyLaterActionCannotPassAnEarlierIncompletePlan()
    {
        var a=Turn("a",ManeuverKind.TurnLeft,80,100);
        var b=Turn("b",ManeuverKind.TurnRight,200,230);
        var plan=new NavigationEventPlanner().Build("s","r",Now,0,[a,b],true,false,false,new(),
            unresolvedSpans:[new(145,165){NeedsMapObjects=true}],confirmedRouteEndAlong:600);
        Assert.Empty(plan.Events);Assert.Empty(plan.Triggers);
        Assert.Equal(NavigationBriefingReason.WaitingForCombination,Assert.Single(plan.ActionPlanning,action=>action.EventId.StartsWith("a@")).Reason);
        Assert.Equal(NavigationBriefingReason.WaitingForActionEvidence,Assert.Single(plan.ActionPlanning,action=>action.EventId.StartsWith("b@")).Reason);
    }

    [Fact]
    public void MissingPreviousActionEndHoldsAReadyFollowingPlan()
    {
        var a=Turn("a",ManeuverKind.TurnLeft,80,110) with{EndDistanceMeters=null};
        var b=Turn("b",ManeuverKind.TurnRight,200,230);
        var planner=new NavigationEventPlanner();
        var scheduler=new SpeechTriggerScheduler();
        var pending=planner.Build("s","r",Now,0,[a,b],true,false,false,scheduler,
            confirmedRouteEndAlong:600);
        Assert.Empty(pending.Triggers);
        Assert.Equal(NavigationBriefingReason.WaitingForPreviousPlan,
            Assert.Single(pending.ActionPlanning,action=>action.EventId.StartsWith("b@")).Reason);
        var ready=planner.Build("s","r",Now,0,[a with{EndDistanceMeters=110},b],true,false,false,scheduler,
            confirmedRouteEndAlong:600);
        Assert.Contains(ready.Triggers,trigger=>trigger.EventId.StartsWith("b@")&&trigger.StrictCrossing&&trigger.AlongMeters==110);
    }

    [Theory]
    [InlineData(289.9,false,false)]
    [InlineData(290,false,true)]
    [InlineData(191,true,true)]
    public void RouteEvidenceCanExcludeCombinationAndFinalizeASingleSentence(double through,bool terminal,bool finalized)
    {
        var action=Turn("a",ManeuverKind.TurnLeft,160,190);
        var plan=new NavigationEventPlanner().Build("s","r",Now,0,[action],true,false,false,new(),
            confirmedRouteEndAlong:through,routeEndKnown:terminal);
        if(finalized)
            Assert.Equal(NavigationPrompts.Execute(action.Kind),Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution).Text);
        else
            Assert.Empty(plan.Triggers);
    }

    [Fact]
    public void LaneWordingForACombinationUsesThePlannedExecutionPoint()
    {
        var a=Turn("a",ManeuverKind.TurnLeft,500,550);
        var b=Turn("b",ManeuverKind.TurnRight,620,660) with
            {JunctionLaneInstruction="右转，请走右侧车道"};
        var planner=new NavigationEventPlanner();
        var scheduler=new SpeechTriggerScheduler();
        string ExecutionAt(double position)
        {
            var plan=planner.Build("s","r",Now,position,[Relative(a),Relative(b)],true,false,false,scheduler,
                confirmedRouteEndAlong:660,routeEndKnown:true);
            return Assert.Single(plan.Triggers,t=>t.EventId.StartsWith("a@")&&t.Kind==SpeechTriggerKind.Execution).Text;
            NavigationManeuver Relative(NavigationManeuver action)=>action with
                {DistanceMeters=action.DistanceMeters-position,EndDistanceMeters=action.EndDistanceMeters-position};
        }

        string expected=NavigationPrompts.Then(NavigationPrompts.Execute(a.Kind),b.Kind,120,b.JunctionLaneInstruction);
        Assert.Equal(expected,ExecutionAt(0));
        Assert.Equal(expected,ExecutionAt(450));
    }

    [Fact]
    public void AConfirmedTollBoundaryCanExcludeAnOrdinaryCombination()
    {
        var a=Turn("a",ManeuverKind.TurnLeft,80,110);
        var toll=Turn("toll",ManeuverKind.ApproachTollGate,150,150);
        var plan=new NavigationEventPlanner().Build("s","r",Now,0,[a],true,false,false,new(),
            passageConstraints:[toll],confirmedRouteEndAlong:160);
        Assert.Equal(NavigationPrompts.Execute(a.Kind),Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution).Text);
    }

    [Theory]
    [InlineData(10000)]
    [InlineData(10060)]
    public void NearbyExitKeepsBothExecutionsIndependentWhenTheSpokenDistanceIsOutOfRange(double startToStart)
    {
        double next = 100 + startToStart;
        var plan = Plan(next - 30, next);
        Assert.Equal("向右前方行驶。", Execution(plan).Text);
        Assert.Equal("向右前方行驶。", Assert.Single(plan.Triggers, t => t.Kind == SpeechTriggerKind.Execution
            && t.EventId.StartsWith("next@")).Text);
    }
}
