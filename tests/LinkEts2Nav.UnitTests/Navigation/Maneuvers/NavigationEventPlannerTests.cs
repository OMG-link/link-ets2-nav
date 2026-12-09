using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
namespace LinkEts2Nav.UnitTests;
[Trait("Group", "Maneuvers")]
public sealed class NavigationEventPlannerTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.Parse("2026-11-11T00:00:00Z");
    private static NavigationManeuver Turn(double distance,string id="turn")=>new(id,ManeuverKind.TurnLeft,distance,"in","out"){JunctionId=id,EndDistanceMeters=distance+50};
    [Theory]
    [InlineData(25,null)] [InlineData(55,"五十米后，左转。")] [InlineData(88,"五十米后，左转。")]
    [InlineData(128,"一百米后，左转。")] [InlineData(158,"一百五十米后，左转。")]
    [InlineData(210,"两百米后，左转。")] [InlineData(388,"三百五十米后，左转。")]
    public void LateDiscoveryCreatesAnImmediateBriefingAndIndependentExecutionPoint(double initial,string? briefing)
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        IReadOnlyList<GuidanceTriggerResult> Step(double distance)
        {
            timeline.Publish(planner.Build("s","r",Now,1000-distance,[Turn(distance)],true,false,false,scheduler));
            return scheduler.Update(timeline,Now,0);
        }
        var first=Step(initial).Where(r=>r.Disposition==TriggerDisposition.Queued).ToArray();
        if(briefing is null)Assert.Empty(first);else Assert.Equal(briefing,Assert.Single(first).Trigger.Text);
        Assert.Equal("左转。",Assert.Single(Step(20),r=>r.Disposition==TriggerDisposition.Queued).Trigger.Text);
        Assert.Empty(Step(19));
    }
    [Theory]
    [InlineData(149.999,100,false)] [InlineData(150,100,true)] [InlineData(158,100,true)]
    [InlineData(210,100,true)] [InlineData(349.999,200,false)] [InlineData(350,200,true)]
    [InlineData(388,200,true)] [InlineData(388,100,true)]
    [InlineData(749.999,500,false)] [InlineData(750,500,true)]
    [InlineData(1000.001,1000,true)] [InlineData(1500,1000,true)]
    public void FirstRawDistanceKeepsTheImmediateLowerStageAtTheIntervalMidpoint(double initial,double next,bool spoken)
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        t.Publish(p.Build("s","r",Now,0,[Turn(initial)],true,false,false,s));s.Update(t,Now,0);
        t.Publish(p.Build("s","r",Now,initial-next,[Turn(next)],true,false,false,s));
        Assert.Equal(spoken,s.Update(t,Now,0).Any(r=>r.Disposition==TriggerDisposition.Queued));
    }
    [Fact]
    public void FutureEventsAndTheirAudioExistBeforeTheyBecomeTheCurrentAction()
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        t.Publish(p.Build("s","r",Now,0,[Turn(300),Turn(1400,"later")],true,false,false,s));
        Assert.Equal(2,t.Sources[0].Events.Count);
        Assert.Contains(t.Sources[0].Triggers,x=>x.EventId.StartsWith("later@")&&x.Kind==SpeechTriggerKind.Execution&&x.Enabled);
        Assert.Contains("五百米后，左转。",s.Prepare(t,Now));
        Assert.All(s.Update(t,Now,0),r=>Assert.StartsWith("turn@",r.Event.Id));
        t.Publish(p.Build("s","r",Now,300,[Turn(1100,"later")],true,true,false,s));
        Assert.DoesNotContain(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued&&r.Event.Id.StartsWith("later@"));Assert.NotEmpty(s.Prepare(t,Now));
        t.Publish(p.Build("s","r",Now,351,[Turn(1049,"later")],true,false,false,s));
        Assert.Equal("沿当前道路，继续行驶一公里。",Assert.Single(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued).Trigger.Text);
        t.Publish(p.Build("s","r",Now,400,[Turn(1000,"later")],true,false,false,s));
        Assert.Equal("一公里后，左转。",Assert.Single(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued).Trigger.Text);
    }
    [Fact]
    public void FastHundredMeterPointStaysPreparedAndIsConsumedWithoutDroppingExecution()
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        t.Publish(p.Build("s","r",Now,0,[Turn(200)],true,false,false,s));s.Update(t,Now,0);
        Assert.Contains("一百米后，左转。",s.Prepare(t,Now));
        t.Publish(p.Build("s","r",Now,100,[Turn(100)],true,false,false,s));
        Assert.Equal(TriggerDisposition.SpeedSkipped,Assert.Single(s.Update(t,Now,60/3.6)).Disposition);
        t.Publish(p.Build("s","r",Now,180,[Turn(20)],true,false,false,s));
        Assert.Equal("左转。",Assert.Single(s.Update(t,Now,60/3.6)).Trigger.Text);
    }
    [Theory]
    [InlineData(55,"五十米后，近端动作。")] [InlineData(88,"五十米后，近端动作。")]
    [InlineData(120,"一百米后，近端动作。")]
    public void TheAssignedHundredStageKeepsNearWordingAndSpeedFiltering(double distance,string text)
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        var action=Turn(distance) with{Instruction="远端动作",NearInstruction="近端动作"};
        var plan=p.Build("s","r",Now,0,[action],true,false,false,s);t.Publish(plan);
        var first=Assert.Single(plan.Triggers,x=>x.Kind==SpeechTriggerKind.Overview);
        Assert.Equal(text,first.Text);Assert.Equal(60,first.SkipAtSpeedKph);
        Assert.Contains(text,s.Prepare(t,Now));
        Assert.Equal(TriggerDisposition.SpeedSkipped,Assert.Single(s.Update(t,Now,60/3.6)).Disposition);
        t.Publish(p.Build("s","r",Now,distance-20,[action with{DistanceMeters=20,EndDistanceMeters=70}],true,false,false,s));
        Assert.Equal("近端动作。",Assert.Single(s.Update(t,Now,60/3.6),r=>r.Disposition==TriggerDisposition.Queued).Trigger.Text);
    }
    [Theory]
    [InlineData(0,20)] [InlineData(5,20)] [InlineData(60,100d/3)]
    [InlineData(90,50)] [InlineData(120,200d/3)] [InlineData(240,400d/3)]
    public void ExecutionUsesTwoSecondsOrTwentyMetersWhicheverIsEarlier(double kph,double distance)
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        IReadOnlyList<GuidanceTriggerResult> Step(double remaining)
        {
            timeline.Publish(planner.Build("s","r",Now,1000-remaining,[Turn(remaining)],true,false,false,scheduler));
            return scheduler.Update(timeline,Now,kph/3.6);
        }
        Step(500);
        Assert.Contains("左转。",scheduler.Prepare(timeline,Now));
        Assert.DoesNotContain(Step(distance+.1),r=>r.Trigger.Kind==SpeechTriggerKind.Execution&&r.Disposition==TriggerDisposition.Queued);
        Assert.Contains(Step(distance-.001),r=>r.Trigger.Kind==SpeechTriggerKind.Execution&&r.Disposition==TriggerDisposition.Queued);
        Assert.DoesNotContain(Step(10),r=>r.Disposition==TriggerDisposition.Queued);
    }
    [Fact]
    public void AccelerationCanTriggerWithinTheWindowAndBrakingDoesNotRearmIt()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        timeline.Publish(planner.Build("s","r",Now,0,[Turn(500)],true,false,false,scheduler));scheduler.Update(timeline,Now,0);
        timeline.Publish(planner.Build("s","r",Now,450,[Turn(50)],true,false,false,scheduler));
        Assert.DoesNotContain(scheduler.Update(timeline,Now,10),r=>r.Trigger.Kind==SpeechTriggerKind.Execution);
        Assert.Equal("左转。",Assert.Single(scheduler.Update(timeline,Now,30),r=>r.Disposition==TriggerDisposition.Queued).Trigger.Text);
        Assert.Empty(scheduler.Update(timeline,Now,0));
    }
    [Fact]
    public void HighSpeedDoesNotMoveExecutionBeforeThePreviousActionsEnd()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        timeline.Publish(planner.Build("s","r",Now,0,[Turn(100,"first"),Turn(200,"second")],true,false,false,scheduler));
        scheduler.Update(timeline,Now,100);
        timeline.Publish(planner.Build("s","r",Now,150,[Turn(50,"second")],true,false,false,scheduler));
        Assert.DoesNotContain(scheduler.Update(timeline,Now,100),r=>r.Event.Id.StartsWith("second@")&&r.Disposition==TriggerDisposition.Queued);
        timeline.Publish(planner.Build("s","r",Now,151,[Turn(49,"second")],true,false,false,scheduler));
        Assert.Contains(scheduler.Update(timeline,Now,100),r=>r.Event.Id.StartsWith("second@")&&r.Trigger.Kind==SpeechTriggerKind.Execution&&r.Disposition==TriggerDisposition.Queued);
    }

    [Fact]
    public void ExecutionIncludesTheNearbyNextActionWithoutAnotherAfterPrefix()
    {
        var planner=new NavigationEventPlanner();
        var plan=planner.Build("s","r",Now,0,[Turn(20),Turn(80,"second")],true,false,false,new());
        Assert.Equal("左转，然后六十米左转。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("turn@")&&t.Kind==SpeechTriggerKind.Execution).Text);
    }
    [Theory]
    [InlineData(40, "左转，然后九十米左转。")]
    [InlineData(50, "左转，然后一百米左转。")]
    [InlineData(100, "左转。")]
    [InlineData(10010, "左转。")]
    public void LateRerouteUsesThePhysicalExitAndKeepsTheNewTurnsOwnExecution(double afterExit, string expectedFirst)
    {
        var planner = new NavigationEventPlanner();
        var scheduler = new SpeechTriggerScheduler();
        var first = Turn(20, "first");
        double nextAlong = first.EndDistanceMeters!.Value + afterExit;
        planner.Build("s", "old", Now, 0, [first, Turn(nextAlong + 500, "old-branch")],
            true, false, false, scheduler);
        // The new turn is discovered only 55 m ahead, regardless of how far the truck
        // has already driven since the previous turn.
        double playerAtReroute = nextAlong - 55;
        var plan = planner.Build("s", "new", Now.AddSeconds(1), playerAtReroute, [Turn(55, "new-branch")],
            true, false, false, scheduler, replaceRoute: true);
        Assert.DoesNotContain(plan.Events, e => e.Id.StartsWith("old-branch@"));
        Assert.Equal(expectedFirst, Assert.Single(plan.Triggers, t => t.EventId.StartsWith("first@")
            && t.Kind == SpeechTriggerKind.Execution).Text);
        Assert.Equal("左转。", Assert.Single(plan.Triggers, t => t.EventId.StartsWith("new-branch@")
            && t.Kind == SpeechTriggerKind.Execution).Text);
        var timeline = new GuidanceTimeline();
        timeline.Publish(plan);
        scheduler.Update(timeline, Now.AddSeconds(1), 10);
        timeline.Publish(planner.Build("s", "new", Now.AddSeconds(5), playerAtReroute + 45,
            [Turn(10, "new-branch")], true, false, false, scheduler));
        var triggered = scheduler.Update(timeline, Now.AddSeconds(5), 10);
        Assert.Contains(triggered, t => t.Disposition == TriggerDisposition.Queued
            && t.Trigger.EventId.StartsWith("new-branch@") && t.Trigger.Kind == SpeechTriggerKind.Execution
            && t.Trigger.Text == "左转。");
    }
    [Fact]
    public void RoundaboutExitHasOnlyExecutionAndStandaloneStraightRemainsStructural()
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        NavigationManeuver[] maneuvers=[new("straight",ManeuverKind.Straight,40,"a","b"){EndDistanceMeters=80},
            new("merge",ManeuverKind.MergeLeft,400,"b","c"){AnnouncementMode=NavigationAnnouncementMode.Silent,EndDistanceMeters=450},
            new("exit",ManeuverKind.ExitRoundabout,600,"c","d"){ExecutionOnly=true,EndDistanceMeters=650}];
        t.Publish(p.Build("s","r",Now,0,maneuvers,true,false,false,s));
        Assert.DoesNotContain(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued);
        var plan=t.Sources[0];t.Publish(plan with{PlayerAlongMeters=20});
        Assert.DoesNotContain(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued);
        Assert.DoesNotContain(plan.Triggers,t=>t.EventId.StartsWith("straight@"));
        Assert.Single(t.Sources[0].Triggers,x=>x.EventId.StartsWith("exit@"));
    }

    [Fact]
    public void DedicatedForkChoosesLaneAtOpeningAndReleasesNextBriefingAfterItsPhysicalExit()
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        var fork=new NavigationManeuver("fork",ManeuverKind.ChooseLanes,100,"in","out")
            {EndDistanceMeters=300,Instruction="走最右侧车道",ForkInstruction=new(ManeuverKind.ChooseLanes,false,"走最右侧车道",[2],[2])};
        t.Publish(p.Build("s","r",Now,0,[fork,Turn(700,"next")],true,false,false,s));
        Assert.Contains("一百米后，走最右侧车道。",s.Prepare(t,Now));
        Assert.DoesNotContain(s.Prepare(t,Now),x=>x.Contains("个路口走"));
        s.Update(t,Now,0);
        t.Publish(p.Build("s","r",Now,80,[fork with{DistanceMeters=20,EndDistanceMeters=220},Turn(620,"next")],true,false,false,s));
        Assert.Equal("走最右侧车道。",Assert.Single(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued).Trigger.Text);
        t.Publish(p.Build("s","r",Now,300,[Turn(400,"next")],true,false,false,s));
        Assert.DoesNotContain(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Ended||r.Disposition==TriggerDisposition.Queued);
        t.Publish(p.Build("s","r",Now,301,[Turn(399,"next")],true,false,false,s));
        var results=s.Update(t,Now,0);
        Assert.Contains(results,r=>r.Disposition==TriggerDisposition.Ended);
        Assert.Equal("四百米后，左转。",Assert.Single(results,r=>r.Disposition==TriggerDisposition.Queued).Trigger.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterProofOfMainContinuationDoesNotEndTheSeriesBeforeItsPhysicalExit(bool distinctThroughAction)
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        var fork=new NavigationManeuver("fork",ManeuverKind.ChooseLanes,100,"a","b")
            {EntryDistanceMeters=90,EndDistanceMeters=200,Instruction="走左侧两车道",ForkInstruction=new(ManeuverKind.ChooseLanes,false,"走左侧两车道",[0,1],[0,1])};
        t.Publish(p.Build("s","r",Now,0,[fork],true,false,false,s));
        Assert.Contains(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued);
        var main=fork with{Id=distinctThroughAction?"confirmed-through":fork.Id,EntryDistanceMeters=89,Kind=ManeuverKind.Straight,IsMainRoadContinuation=true,AnnouncementMode=NavigationAnnouncementMode.Silent,
            ForkInstruction=fork.ForkInstruction with{Silent=true}};
        t.Publish(p.Build("s","r",Now,1,[main],true,false,false,s));
        var result=s.Update(t,Now,0);
        Assert.DoesNotContain(result,r=>r.Disposition is TriggerDisposition.Ended or TriggerDisposition.Queued);
        Assert.Empty(t.Sources[0].Triggers);
        t.UpdateProgress("navigation","s",202,Now,true);
        Assert.Contains(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Ended&&r.Event.Id.StartsWith("fork@"));
    }
}
