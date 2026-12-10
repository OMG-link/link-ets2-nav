using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class StructuralStraightGuidanceTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.Parse("2026-11-13T00:00:00Z");
    // Synthetic physical junctions occupy a known 30-metre interval and have legal side exits in both directions.
    private static NavigationManeuver S(string id,double distance,bool minor=false,NavigationJunctionKind kind=NavigationJunctionKind.Ordinary)
        =>new(id,ManeuverKind.Straight,distance,"in","out")
            {JunctionId=id,EndDistanceMeters=distance+30,IsMinorStraight=minor,JunctionKind=kind,StraightExitSides=NavigationSide.Left|NavigationSide.Right};
    private static NavigationManeuver A(string id,double distance,NavigationJunctionKind kind=NavigationJunctionKind.Ordinary)
        =>new(id,ManeuverKind.TurnLeft,distance,"in","out"){JunctionId=id,EndDistanceMeters=distance+30,JunctionKind=kind,UseJunctionOrdinal=true};
    private static GuidanceSourcePlan Plan(params NavigationManeuver[] input)
        =>new NavigationEventPlanner().Build("s","r",Now,0,input,true,false,false,new());
    private static SpeechTrigger[] Assist(GuidanceSourcePlan plan)=>plan.Triggers.Where(t=>t.Kind==SpeechTriggerKind.ActionAssist).ToArray();
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StraightIsStructuralAndDoesNotBlockTheNextActionOrThenWording(bool publishInBatches)
    {
        var b=A("first",100);
        var straight=S("straight",150);
        var c=A("last",180);
        var planner=new NavigationEventPlanner();
        var scheduler=new SpeechTriggerScheduler();
        GuidanceSourcePlan Build(NavigationManeuver[] actions,double end,bool terminal)
            =>planner.Build("s","r",Now,0,actions,true,false,false,scheduler,"road",
                sdkRouteGeneration:1,confirmedRouteEndAlong:end,routeEndKnown:terminal);
        if(publishInBatches)
        {
            var partial=Build([b,straight],180,false);
            Assert.Equal(100,partial.NavigationResumeAlong);
            Assert.Empty(partial.Triggers);
        }
        var plan=publishInBatches
            ?planner.Continue(planner.ConfirmIncrement("s",0,[b,c],scheduler,"road",null,1,[],[],210,true),
                "s","r",Now,0,true,false,scheduler,"road",null,null,[],210)
            :Build([b,straight,c],210,true);
        Assert.False(NavigationEventPlanner.IsNavigationAction(S("s",0)));
        Assert.Contains(plan.Events,e=>e.Id.StartsWith("straight@"));
        Assert.DoesNotContain(plan.Triggers,t=>t.EventId.StartsWith("straight@"));
        Assert.Equal(130,Assert.Single(plan.Triggers,t=>t.Id.StartsWith("last@")&&t.Kind==SpeechTriggerKind.Overview).AlongMeters);
        Assert.Equal("左转，然后八十米左转。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("first@")&&t.Kind==SpeechTriggerKind.Execution).Text);
        var timeline=new GuidanceTimeline();
        timeline.Publish(plan);
        timeline.UpdateProgress("navigation","s",131,Now,true);
        var cue=Assert.Single(scheduler.Update(timeline,Now,0),result=>result.Trigger.Kind==SpeechTriggerKind.ActionAssist);
        Assert.Equal("直行通过当前路口。",cue.Trigger.Text);
        timeline.UpdateProgress("navigation","s",181,Now,true);
        Assert.Contains(scheduler.Update(timeline,Now,0),result=>result.Sequence.Id==cue.Sequence.Id&&result.Disposition==TriggerDisposition.Ended);
    }
    [Fact]
    public void OrdinaryCountsAtTwoHundredAndExcludesMinorAndTargetDuplicatePorts()
    {
        var plan=Plan(S("first",850),S("minor",900,true),S("ramp",950,minor:true,kind:NavigationJunctionKind.Ramp),
            S("target-straight",990) with{JunctionId="target"},A("target",1000));
        Assert.Equal("两百米后，在第三个路口左转。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("target@")&&t.Id.EndsWith(":200")).Text);
        var assists=Assist(plan);Assert.Equal(2,assists.Length);
        Assert.Equal(new[]{"直行通过第一个路口。","直行通过第二个路口。"},assists.Select(t=>t.Text));
        Assert.Equal(new double[]{830,930},assists.Select(t=>t.AlongMeters));
        Assert.All(assists,t=>Assert.Equal(10,t.Priority));
    }

    [Fact]
    public void AnIncrementReplansOnlyThePassagesInTheChangedBriefingWindow()
    {
        var early=S("early",160);
        var late=S("late",560) with{StraightExitSidesPending=true};
        var planner=new NavigationEventPlanner();
        var scheduler=new SpeechTriggerScheduler();
        var initial=planner.Build("s","r",Now,0,[early,A("first",200),late,A("second",600)],true,false,false,
            scheduler,"road",sdkRouteGeneration:1,confirmedRouteEndAlong:630,routeEndKnown:true);
        var original=Assert.Single(initial.Sequences,sequence=>sequence.Id.Contains(":through:"));
        Assert.Contains("early@",original.Id);

        GuidanceSourcePlan Continue(params NavigationManeuver[] evidence)
            =>planner.Continue(planner.ConfirmIncrement("s",0,evidence,scheduler,"road",null,1,[],[],630,true),
                "s","r",Now,0,true,false,scheduler,"road",null,null,[],630);

        Assert.Same(original,Assert.Single(Continue().Sequences,sequence=>sequence.Id.Contains(":through:")));
        Assert.Empty(planner.RebuiltPassageActionIds);
        var updated=Continue(late with{StraightExitSidesPending=false});
        Assert.StartsWith("second@",Assert.Single(planner.RebuiltPassageActionIds));
        Assert.Same(original,Assert.Single(updated.Sequences,sequence=>sequence.Id==original.Id));
        Assert.Contains(updated.Sequences,sequence=>sequence.Id.Contains(":through:late@"));
        Assert.Empty(planner.RebuiltSpeechActionIds);
        Continue();
        Assert.Empty(planner.RebuiltPassageActionIds);
    }
    [Fact]
    public void RampCountsAtTwoHundredAndEarlierJunctionGetsAnUnnumberedHelper()
    {
        var plan=Plan(S("first",600),S("second",850),A("ramp",1000,NavigationJunctionKind.Ramp));
        Assert.Equal("五百米后，左转。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("ramp@")&&t.Id.EndsWith(":500")).Text);
        Assert.Equal("两百米后，在第二个路口左转。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("ramp@")&&t.Id.EndsWith(":200")).Text);
        Assert.Equal(new[]{"直行通过当前路口。","直行通过第一个路口。"},Assist(plan).Select(t=>t.Text));
    }
    [Theory]
    [InlineData(150,NavigationJunctionKind.Ordinary,"一百五十米后，在第二个路口左转。")]
    [InlineData(450,NavigationJunctionKind.Ramp,"四百五十米后，左转。")]
    public void InitialPreviewInsideTheCountingRangeIncludesTheOrdinal(double distance,NavigationJunctionKind kind,string expected)
    {
        var plan=Plan(S("s",50),A("target",distance,kind));
        Assert.Equal(expected,Assert.Single(plan.Triggers,t=>t.Id.StartsWith("target@")&&t.Kind==SpeechTriggerKind.Overview).Text);
    }
    [Fact]
    public void FerryBoardingIsNotAJunctionOrdinalAndHasNoDirectionalPassageHelp()
    {
        var ferry=A("port",1000) with{Kind=ManeuverKind.BoardFerry,Instruction="进入码头",NearInstruction="进入码头，按导航方向乘坐轮渡"};
        var plan=Plan(S("junction",850),ferry);
        Assert.Equal("两百米后，进入码头。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("port@")&&t.Id.EndsWith(":200")).Text);
        Assert.Empty(Assist(plan));
        Assert.DoesNotContain(plan.Triggers,t=>t.Text.Contains("个路口进入码头"));
    }
    [Fact]
    public void ACountedStraightFirstDiscoveredWithinTwentyMetersGetsAnImmediateHelper()
    {
        var plan=Plan(S("s",10),A("target",150));
        Assert.Equal(0,Assert.Single(Assist(plan)).AlongMeters);
        var helper=Assert.Single(plan.Sequences,s=>s.Id.Contains(":through:"));Assert.Equal(40,helper.EndAlongMeters);
    }
    [Theory]
    [InlineData(300,"三百米后，在第二个路口左转。",false)]
    [InlineData(350,"三百五十米后，左转。",true)]
    [InlineData(400,"四百米后，左转。",true)]
    public void TheEffectiveFirstStageOwnsJunctionCounting(double distance,string overview,bool futureCount)
    {
        var plan=Plan(S("s",distance-50),A("target",distance));
        Assert.Equal(overview,Assert.Single(plan.Triggers,t=>t.Id.StartsWith("target@")&&t.Kind==SpeechTriggerKind.Overview).Text);
        Assert.Equal(futureCount,plan.Triggers.Any(t=>t.Id.StartsWith("target@")&&t.Id.EndsWith(":200")));
        Assert.Equal("直行通过第一个路口。",Assert.Single(Assist(plan)).Text);
    }
    [Fact]
    public void AnAdvancedCountStageNumbersTheWholeIntervalFromItsActualFirstPoint()
    {
        var plan=Plan(S("early",50),S("late",200),A("target",300));
        Assert.Equal("三百米后，在第三个路口左转。",Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Overview).Text);
        Assert.Equal(new[]{"直行通过第一个路口。","直行通过第二个路口。"},Assist(plan).Select(t=>t.Text));
        Assert.Equal(2,plan.Sequences.Count(s=>s.Id.Contains(":through:")));
    }
    [Fact]
    public void AnAdvancedFiveHundredStageStartsUnnumberedPassagesAtItsActualFirstPoint()
    {
        var plan=Plan(S("early",50),S("late",500),A("target",600));
        Assert.Equal(new[]{"直行通过当前路口。","直行通过第一个路口。"},Assist(plan).Select(t=>t.Text));
    }
    [Fact]
    public void AFirstHundredStageDoesNotInventAnUnannouncedOrdinal()
    {
        var plan=Plan(S("early",50),A("target",120));
        Assert.Equal("一百米后，左转。",Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Overview).Text);
        Assert.Equal("直行通过当前路口。",Assert.Single(Assist(plan)).Text);
    }
    [Fact]
    public void RoundaboutOmitsTheJunctionOrdinalAndRetainsTheExitNumberAtTheNearStage()
    {
        var ring=A("ring",500) with{Kind=ManeuverKind.EnterRoundabout,UseJunctionOrdinal=false,Instruction="进入环岛",NearInstruction="进入环岛，请从第二出口驶出"};
        var plan=Plan(S("s",400),ring);
        Assert.Equal("两百米后，进入环岛。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("ring@")&&t.Id.EndsWith(":200")).Text);
        Assert.Equal("一百米后，进入环岛，请从第二出口驶出。",Assert.Single(plan.Triggers,t=>t.Id.StartsWith("ring@")&&t.Id.EndsWith(":100")).Text);
        Assert.Empty(Assist(plan));
    }

    [Theory]
    [InlineData(ManeuverKind.TurnRight, true, "右转", "在第二个路口右转")]
    [InlineData(ManeuverKind.ChooseLanes, true, "分岔口靠右，走右侧车道", "在第二个路口靠右，走右侧车道")]
    [InlineData(ManeuverKind.ChooseLanes, false, "走右侧车道", "走右侧车道")]
    [InlineData(ManeuverKind.KeepRight, false, "提前靠右", "提前靠右")]
    [InlineData(ManeuverKind.Merge, false, "汇入主路", "汇入主路")]
    [InlineData(ManeuverKind.ApproachTollGate, false, "进入收费站", "进入收费站")]
    public void PreviewAndDistanceStagesRespectTheActionsExplicitOrdinalPolicy(
        ManeuverKind kind, bool useOrdinal, string instruction, string expected)
    {
        var target = A("action", 200) with { Kind = kind, Instruction = instruction, UseJunctionOrdinal = useOrdinal };
        var first = Plan(S("before", 100), target);
        var later = Plan(S("before", 400), target with { DistanceMeters = 500, EndDistanceMeters = 530 });
        Assert.Equal("两百米后，" + expected + "。", Assert.Single(first.Triggers, t => t.Kind == SpeechTriggerKind.Overview).Text);
        Assert.Equal("两百米后，" + expected + "。", Assert.Single(later.Triggers, t => t.Id.EndsWith(":200")).Text);
    }
    [Theory]
    [InlineData(3,330)][InlineData(4,430)][InlineData(5,530)]
    public void DenseSummaryIsAtFirstMinusTwoHundredAndEndsAfterTheThirdFromLast(int count,double end)
    {
        var plan=Plan(Enumerable.Range(0,count).Select(i=>S("s"+i,300+i*100)).ToArray());
        var trigger=Assert.Single(Assist(plan));Assert.Equal(100,trigger.AlongMeters);
        Assert.Equal("注意在前方多个路口保持直行。",trigger.Text);
        Assert.Equal(end,Assert.Single(plan.Sequences,s=>s.Id.StartsWith("straight-chain:")).EndAlongMeters);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DenseSummaryWaitsForAClosedChainAndMatchesTheCompleteMap(bool atDestination)
    {
        NavigationManeuver[] input=[S("a",350),S("b",450),S("c",550),S("d",650)];
        var planner=new NavigationEventPlanner();
        var scheduler=new SpeechTriggerScheduler();
        var timeline=new GuidanceTimeline();
        var partial=planner.Build("s","r",Now,0,input[..3],true,false,false,scheduler,"road",
            sdkRouteGeneration:1,confirmedRouteEndAlong:585);
        timeline.Publish(partial);
        Assert.DoesNotContain(partial.Sequences,sequence=>sequence.Id.StartsWith("straight-chain:"));
        double end=atDestination?690:850;
        var delta=planner.ConfirmIncrement("s",0,input[3..],scheduler,"road",null,1,[],[],end,atDestination);
        var ready=planner.Continue(delta,"s","r",Now,0,true,false,scheduler,"road",null,null,[],end);
        timeline.Publish(ready);
        var full=new NavigationEventPlanner().Build("s","r",Now,0,input,true,false,false,new(),"road",
            sdkRouteGeneration:1,confirmedRouteEndAlong:end,routeEndKnown:atDestination);
        SpeechSequence Dense(GuidanceSourcePlan plan)=>Assert.Single(plan.Sequences,sequence=>sequence.Id.StartsWith("straight-chain:"));
        Assert.Equal(480,Dense(ready).EndAlongMeters);
        Assert.Equal(150,Assert.Single(Dense(ready).Triggers).AlongMeters);
        Assert.True(NavigationEventPlanner.Equivalent(Dense(full),Dense(ready)));
    }

    [Fact]
    public void MinorJunctionsDoNotCreateAChainAndTwoHundredMeterGapsBreakIt()
    {
        Assert.Empty(Assist(Plan(S("a",300),S("minor",350,true),S("b",400))));
        Assert.Empty(Assist(Plan(S("a",300),S("b",500),S("c",600))));
    }
    [Fact]
    public void TheSameThreeJunctionsCountForTheTurnAndForDenseStraightGuidance()
    {
        var plan=Plan(S("a",320),S("b",380),S("c",440),A("turn",500));
        Assert.Equal(4,Assist(plan).Length);
        Assert.Contains(plan.Triggers,t=>t.Id.EndsWith(":200")&&t.Text=="两百米后，在第四个路口左转。");
        Assert.Single(plan.Sequences,s=>s.Id.StartsWith("straight-chain:"));
    }
    [Fact]
    public void DenseSummaryIsNotCaughtUpIfTheThirdJunctionIsDiscoveredAfterItsPoint()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();
        planner.Build("s","r",Now,0,[S("a",300),S("b",400)],true,false,false,scheduler);
        var late=planner.Build("s","r",Now,150,[S("a",150),S("b",250),S("c",350)],true,false,false,scheduler);
        Assert.Empty(Assist(late));
        var again=planner.Build("s","r",Now,160,[S("b",240),S("c",340)],true,false,false,scheduler);
        Assert.Empty(Assist(again));
    }
    [Theory]
    [InlineData(70,true,true)][InlineData(100,false,false)]
    public void DenseFixedPointMustNotPrecedeThePreviousActionEnd(double previousDistance,bool present,bool strict)
    {
        var plan=Plan(A("previous",previousDistance),S("a",300),S("b",400),S("c",500));
        Assert.Equal(present,Assist(plan).Length==1);
        if(present)Assert.Equal(strict,Assist(plan)[0].StrictCrossing);
    }
    [Fact]
    public void UnknownPreviousEndOrAnInitialTurnBoundaryCannotProduceADenseSummary()
    {
        Assert.Empty(Assist(Plan(A("previous",50) with{EndDistanceMeters=null},S("a",300),S("b",400),S("c",500))));
        var p=new NavigationEventPlanner();
        var plan=p.Build("s","r",Now,0,[S("a",300),S("b",400),S("c",500)],true,false,false,new(),initialBoundaryAlong:150);
        Assert.Empty(Assist(plan));
    }
    [Fact]
    public void ARealTurnBreaksTheDenseChainBetweenStraightPassages()
    {
        var plan=Plan(S("a",320),A("turn",350),S("b",380),S("c",440));
        Assert.DoesNotContain(plan.Sequences,series=>series.Id.StartsWith("straight-chain:"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DenseStraightAndNumberedTurnWaitTogetherAndDenseSpeechEndsAtItsOwnBoundary(bool publishTurnLater)
    {
        var device=new BusyPlayer();
        await using var playback=new GuidancePlaybackManager(null,device,()=>"test.wav");
        var guidance=new GuidanceCoordinator(playback:playback);
        guidance.Notify("test","s",new("hold","holding playback"));
        await device.Started.Task.WaitAsync(TimeSpan.FromSeconds(4),TestContext.Current.CancellationToken);
        var planner=new NavigationEventPlanner();
        NavigationManeuver[] sites=[S("a",320),S("b",380),S("c",440)];
        var turn=A("turn",500);
        Tick(0,publishTurnLater?sites:[..sites,turn]);
        guidance.UpdateProgress("navigation","s",120,Now,true);
        guidance.Tick(Frame(),Now);
        var dense=Assert.Single(playback.Pending,item=>item.EventId.StartsWith("straight-chain:"));

        if(publishTurnLater)Tick(150,[..sites,turn]);
        guidance.UpdateProgress("navigation","s",300,Now,true);
        guidance.Tick(Frame(),Now);
        Assert.Contains(dense,playback.Pending);
        var left=Assert.Single(playback.Pending,item=>item.TriggerId.StartsWith("turn@")&&item.TriggerId.EndsWith(":200"));
        Assert.Equal("两百米后，在第四个路口左转。",left.Text);

        guidance.UpdateProgress("navigation","s",471,Now,true);
        guidance.Tick(Frame(),Now);
        Assert.DoesNotContain(dense,playback.Pending);
        Assert.Contains(playback.Pending,item=>item.SequenceId==left.SequenceId);

        void Tick(double along,NavigationManeuver[] known)
        {
            var relative=known.Select(m=>m with
                {DistanceMeters=m.DistanceMeters-along,EndDistanceMeters=m.EndDistanceMeters-along}).ToArray();
            guidance.Publish(planner.Build("s","r",Now,along,relative,true,false,false,guidance.Scheduler,"f"));
            guidance.Tick(Frame(),Now);
        }
    }

    private static GameDataSnapshot Frame() => new(new(0,0,0,0,0,100,true,false,1,Now),
        RouteSnapshot.Parse([],Now),RouteAvailability.None,"s",true);

    private sealed class BusyPlayer : IGuidanceAudioPlayer
    {
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PlayAsync(string file,CancellationToken token)
        {
            Started.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan,token);
        }
    }

    [Fact]
    public void LearningTheDenseSeriesEndAfterItsPointDoesNotCatchUpOrResurrectSpeech()
    {
        var p=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        timeline.Publish(p.Build("s","r",Now,0,[S("a",300) with{EndDistanceMeters=null},S("b",400),S("c",500)],true,false,false,scheduler));
        Assert.Empty(Assist(timeline.Sources[0]));
        timeline.Publish(p.Build("s","r",Now,150,[S("a",150),S("b",250),S("c",350)],true,false,false,scheduler));
        Assert.DoesNotContain(scheduler.Update(timeline,Now,0),r=>r.Disposition==TriggerDisposition.Queued);
        timeline.Publish(p.Build("s","r",Now,160,[S("a",140),S("b",240),S("c",340)],true,false,false,scheduler));
        Assert.DoesNotContain(scheduler.Update(timeline,Now,0),r=>r.Disposition==TriggerDisposition.Queued);
        Assert.DoesNotContain(scheduler.Prepare(timeline,Now),s=>s.StartsWith("注意在前方多个"));
    }
    [Fact]
    public void LearningThePreviousActionEndAfterTheDensePointDoesNotCatchUpItsSummary()
    {
        var p=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        timeline.Publish(p.Build("s","r",Now,0,[A("previous",50) with{EndDistanceMeters=null},S("a",300),S("b",400),S("c",500)],true,false,false,scheduler));
        scheduler.Update(timeline,Now,0);
        timeline.Publish(p.Build("s","r",Now,150,[A("previous",-100),S("a",150),S("b",250),S("c",350)],true,false,false,scheduler));
        Assert.DoesNotContain(scheduler.Update(timeline,Now,0),r=>r.Trigger.Kind==SpeechTriggerKind.ActionAssist&&r.Disposition==TriggerDisposition.Queued);
    }
    [Fact]
    public void StartingInsideARoundaboutKeepsItsOwnExitCuesBeforeTheSharedExternalEnd()
    {
        var exit=new NavigationManeuver("ring-exit",ManeuverKind.ExitRoundabout,50,"ring","ring")
            {JunctionId="ring",EndDistanceMeters=200,SpeechSequenceId="ring",SpeechSequenceStartDistanceMeters=-100,
                SpeechSequenceOrder=1,ExecutionOnly=true};
        var plan=new NavigationEventPlanner().Build("s","r",Now,100,[exit,A("next",400)],true,false,false,new(),initialBoundaryAlong:300);
        Assert.Equal(130,Assert.Single(plan.Triggers,t=>t.EventId.StartsWith("ring-exit")).AlongMeters);
        Assert.Equal(300,Assert.Single(plan.Triggers,t=>t.Id.StartsWith("next@")&&t.Kind==SpeechTriggerKind.Overview).AlongMeters);
        Assert.Equal(300,Assert.Single(plan.Sequences,s=>s.Id.StartsWith("ring:")).EndAlongMeters);
    }
    [Fact]
    public void NumberedHelperEndsStrictlyAfterItsOwnPhysicalJunction()
    {
        var p=Plan(S("s",100),A("target",150));var t=new GuidanceTimeline();var scheduler=new SpeechTriggerScheduler();
        t.Publish(p with{PlayerAlongMeters=80});Assert.Contains(scheduler.Update(t,Now,0),r=>r.Trigger.Kind==SpeechTriggerKind.ActionAssist&&r.Disposition==TriggerDisposition.Queued);
        t.Publish(p with{PlayerAlongMeters=130});Assert.DoesNotContain(scheduler.Update(t,Now,0),r=>r.Event.Id.Contains(":through:")&&r.Disposition==TriggerDisposition.Ended);
        t.Publish(p with{PlayerAlongMeters=131});Assert.Contains(scheduler.Update(t,Now,0),r=>r.Event.Id.Contains(":through:")&&r.Disposition==TriggerDisposition.Ended);
    }
    [Theory]
    [InlineData(1000,"一公里后，左转。")][InlineData(2000,"沿当前道路，继续行驶两公里。")]
    [InlineData(2050,"沿当前道路，继续行驶两公里。")]
    public void OnlyDistancesOverOneKilometerUseContinueDistance(double distance,string expected)
        =>Assert.Equal(expected,Assert.Single(Plan(A("target",distance)).Triggers,t=>t.Kind==SpeechTriggerKind.Overview).Text);
    [Fact]
    public void AnUnknownNextActionUsesTheActualConfirmedEndEvenWithStraightStructureAhead()
    {
        var p=new NavigationEventPlanner();var plan=p.Build("s","r",Now,0,[S("s",100)],true,false,true,new(),confirmedContinuationEndAlong:300);
        var continuation=Assert.Single(plan.Sequences,s=>s.Id.StartsWith("continuation:"));
        Assert.Equal(300,continuation.EndAlongMeters);Assert.Equal(NavigationPrompts.Continue(),Assert.Single(continuation.Triggers).Text);
        Assert.Equal(0,Assert.Single(continuation.Triggers).AlongMeters);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothPassageHelpersUseTwoSecondWindowAndTheirOwnPhysicalEnd(bool numbered)
    {
        double site=numbered?850:600;
        var plan=Plan(S("s",site),A("target",1000));
        var helper=Assert.Single(Assist(plan));Assert.NotNull(helper.Window);
        Assert.Equal(numbered?"直行通过第一个路口。":"直行通过当前路口。",helper.Text);
        Assert.Equal(site-20,helper.AlongMeters);
        var series=Assert.Single(plan.Sequences,s=>s.Id.Contains(":through:"));Assert.Equal(site+30,series.EndAlongMeters);
        var timeline=new GuidanceTimeline();var scheduler=new SpeechTriggerScheduler();
        timeline.Publish(plan with{PlayerAlongMeters=site-51});
        Assert.DoesNotContain(scheduler.Update(timeline,Now,25),r=>r.Trigger.Id==helper.Id&&r.Disposition==TriggerDisposition.Queued);
        timeline.UpdateProgress("navigation","s",site-49,Now,true);
        Assert.Contains(scheduler.Update(timeline,Now,25),r=>r.Trigger.Id==helper.Id&&r.Disposition==TriggerDisposition.Queued);
        timeline.UpdateProgress("navigation","s",site-10,Now,true);
        Assert.DoesNotContain(scheduler.Update(timeline,Now,25),r=>r.Trigger.Id==helper.Id&&r.Disposition==TriggerDisposition.Queued);
        timeline.UpdateProgress("navigation","s",site+31,Now,true);
        Assert.Contains(scheduler.Update(timeline,Now,25),r=>r.Event.Id==helper.EventId&&r.Disposition==TriggerDisposition.Ended);
    }

    [Fact]
    public void SkippingAnUnnumberedWindowStillForcesItsTwentyMeterDeadline()
    {
        var plan=Plan(S("s",600),A("target",1000));var helper=Assert.Single(Assist(plan));
        var timeline=new GuidanceTimeline();var scheduler=new SpeechTriggerScheduler();
        timeline.Publish(plan with{PlayerAlongMeters=585});
        Assert.Contains(scheduler.Update(timeline,Now,0),r=>r.Trigger.Id==helper.Id&&r.Disposition==TriggerDisposition.Queued);
    }

    [Fact]
    public void EarlyPassagesStayUnnumberedAndCanAlsoFormADenseSummary()
    {
        var plan=Plan(S("a",510),S("b",600),S("c",700),S("d",850),A("target",1000));
        Assert.Equal("两百米后，在第二个路口左转。",Assert.Single(plan.Triggers,t=>t.Id.EndsWith(":200")).Text);
        Assert.Equal(new[]{"直行通过当前路口。","直行通过当前路口。","直行通过当前路口。","直行通过第一个路口。"},Assist(plan).Where(t=>!t.Id.StartsWith("straight-chain:")).Select(t=>t.Text));
        Assert.Single(plan.Sequences,s=>s.Id.StartsWith("straight-chain:"));
    }

    [Fact]
    public void InitialPreviewBetweenTwoHundredAndFiveHundredDoesNotMoveOrdinalAnnouncementForward()
    {
        var plan=Plan(S("early",50),S("counted",300),A("target",450,NavigationJunctionKind.Ramp));
        Assert.Equal("四百五十米后，左转。",Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Overview).Text);
        Assert.Equal("两百米后，在第二个路口左转。",Assert.Single(plan.Triggers,t=>t.Id.EndsWith(":200")).Text);
    }

    [Fact]
    public void ARealPassageBeforeANonJunctionDestinationUsesNoOrdinal()
    {
        var destination=A("destination",1000) with{Kind=ManeuverKind.Destination,JunctionId=null};
        var plan=Plan(S("early",600),S("near",850),destination);
        Assert.Empty(Assist(plan));
        Assert.DoesNotContain(plan.Triggers,t=>t.Text.Contains("第"));
    }

    [Fact]
    public void ChangingAPassageFromUnnumberedToNumberedDoesNotRepeatItsConsumedCue()
    {
        var planner=new NavigationEventPlanner();var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        var first=planner.Build("s","r",Now,0,[S("s",600),A("target",1000)],true,false,false,scheduler,"frame");
        var original=Assert.Single(Assist(first));Assert.Equal("直行通过当前路口。",original.Text);
        timeline.Publish(first with{PlayerAlongMeters=580});
        Assert.Contains(scheduler.Update(timeline,Now,0),r=>r.Trigger.Id==original.Id&&r.Disposition==TriggerDisposition.Queued);
        var refined=planner.Build("s","r",Now,580,[S("s",20),A("target",170)],true,false,false,scheduler,"frame");
        var updated=Assert.Single(Assist(refined));Assert.Equal(original.Id,updated.Id);Assert.Equal("直行通过第一个路口。",updated.Text);
        timeline.Publish(refined);
        Assert.DoesNotContain(scheduler.Update(timeline,Now,0),r=>r.Trigger.Id==original.Id&&r.Disposition==TriggerDisposition.Queued);
    }

    [Fact]
    public void EarlyBandChoosesTheJunctionButDoesNotDelayItsCueUntilTheBandEntrance()
    {
        var helper=Assert.Single(Assist(Plan(S("s",500),A("target",1000))));
        Assert.Equal("直行通过当前路口。",helper.Text);
        Assert.Equal(480,helper.AlongMeters);Assert.Equal(0,helper.Window!.StartAlongMeters);
    }
}
