using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

public sealed partial class SpeechSequenceLifecycleTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public async Task EmptyAndPartialMapIncrementsKeepTurnAndStraightAssistQueuedUntilTheirOwnEnds()
    {
        await using var playback=new GuidancePlaybackManager(null,new IncrementPlayer(),()=>null,
            cancellationToken:TestContext.Current.CancellationToken);
        var guidance=new GuidanceCoordinator(playback:playback);
        var planner=new NavigationEventPlanner();
        var turn=new NavigationManeuver("kept-turn",ManeuverKind.TurnRight,200,"a","b")
            {EndDistanceMeters=220,JunctionId="kept-turn",UseJunctionOrdinal=true};
        var straight=new NavigationManeuver("kept-straight",ManeuverKind.Straight,130,"b","c")
            {EndDistanceMeters=140,JunctionId="kept-straight",StraightExitSides=NavigationSide.Right};
        GuidanceSourcePlan Plan()=>Assert.Single(guidance.Timeline.Sources,source=>source.Source=="navigation");
        void Tick(double along)
        {
            var frame=new GameDataSnapshot(new(0,0,along,.5,10,500,true,false,1,Now),RouteSnapshot.Parse([],Now),
                RouteAvailability.None,"s",true);
            guidance.UpdateProgress("navigation","s",along,Now,true);
            guidance.Tick(frame,Now);
        }
        guidance.Publish(planner.Build("s",Now,0,[straight,turn],true,false,false,guidance.Scheduler,"frame",
            sdkRouteGeneration:1,confirmedRouteEndAlong:400));
        Tick(0);
        Tick(112);
        var preserved=playback.Pending.Where(item=>item.EventId.StartsWith("kept-turn@")).ToArray();
        Assert.Equal(2,preserved.Length);
        var prepared=guidance.Scheduler.PreparationPoints(guidance.Timeline,Now)
            .Where(item=>item.Trigger.EventId.StartsWith("kept-turn@")).Select(item=>item.Trigger.Id).ToArray();
        Assert.NotEmpty(prepared);
        var turnSeries=Assert.Single(Plan().Sequences,sequence=>sequence.Id.StartsWith("kept-turn@")&&!sequence.Id.Contains(":through:"));
        var straightSeries=Assert.Single(Plan().Sequences,sequence=>sequence.Id.Contains(":through:"));

        void Update(NavigationManeuver[] delta,double end)
            =>guidance.Publish(planner.Continue(planner.ConfirmIncrement("s",112,delta,guidance.Scheduler,"frame",null,1,[],[],end,false),
                "s",Now,112,true,false,guidance.Scheduler,"frame",null,null,[],end));
        Update([],115);
        var newStraight=straight with{Id="other",JunctionId="other",DistanceMeters=180,EndDistanceMeters=200};
        Update([newStraight],340);
        Assert.Same(turnSeries,Assert.Single(Plan().Sequences,sequence=>sequence.Id==turnSeries.Id));
        Assert.Same(straightSeries,Assert.Single(Plan().Sequences,sequence=>sequence.Id==straightSeries.Id));
        Assert.Equal(preserved,playback.Pending.Where(item=>item.EventId.StartsWith("kept-turn@")));
        Assert.Equal(prepared,guidance.Scheduler.PreparationPoints(guidance.Timeline,Now)
            .Where(item=>item.Trigger.EventId.StartsWith("kept-turn@")).Select(item=>item.Trigger.Id));

        Tick(141);
        Assert.DoesNotContain(playback.Pending,item=>item.SequenceId==straightSeries.Id);
        Assert.Contains(playback.Pending,item=>item.SequenceId==turnSeries.Id);
        Tick(221);
        Assert.DoesNotContain(playback.Pending,item=>item.SequenceId==turnSeries.Id);
    }

    [Theory]
    [InlineData("withdraw")]
    [InlineData("replace")]
    [InlineData("rename")]
    [InlineData("append")]
    [InlineData("wording")]
    [InlineData("point")]
    [InlineData("end")]
    [InlineData("frame")]
    [InlineData("drop-action")]
    public void TimelineRejectsChangesToPublishedNavigation(string change)
    {
        var timeline=new GuidanceTimeline();
        var plan=new NavigationEventPlanner().Build("s",Now,0,[Turn("turn",100,140) with { SdkPassageEnd = new(4, 160) }],true,false,false,
            new(),"frame",sdkRouteGeneration:1,confirmedRouteEndAlong:250);
        timeline.Publish(plan);
        var sequence=Assert.Single(plan.Sequences);
        var item=Assert.Single(sequence.Events);
        var changed=change switch
        {
            "withdraw"=>plan with{Sequences=[]},
            "replace"=>plan with{Sequences=[],ReplacedSequenceIds=[sequence.Id]},
            "rename"=>plan with{Sequences=[new("duplicate",sequence.End,[item with{Id="duplicate",SpeechSequenceId=null}],[])]},
            "append"=>plan with{Sequences=[new(sequence.Id,sequence.End,[item,new("extra",110,"extra"){SpeechSequenceId=sequence.Id}],sequence.Triggers)]},
            "wording"=>plan with{Sequences=[sequence.MapTriggers(trigger=>trigger with{Text="changed"})]},
            "point"=>plan with{Sequences=[sequence.MapTriggers(trigger=>trigger with{AlongMeters=trigger.AlongMeters+1})]},
            "end"=>plan with{Sequences=[new(sequence.Id,new RouteSpeechEnd(141),sequence.Events,sequence.Triggers)]},
            "frame"=>plan with{CoordinateFrame="new-frame"},
            "drop-action"=>plan with{ActionPlanning=[]},
            _=>throw new ArgumentOutOfRangeException(nameof(change))
        };
        Assert.Throws<NavigationContractException>(()=>timeline.Publish(changed));
        Assert.Same(sequence,Assert.Single(timeline.Sources[0].Sequences));
        timeline.ObservePassage("navigation",new SdkRoutePosition(4,160),Now);
        timeline.Publish(plan);
        Assert.True(Assert.Single(timeline.Sources[0].Sequences).Ended);
        timeline.Reset();
        timeline.Publish(plan with{CoordinateFrame="new-frame",NavigationContinuityGeneration=2});
        Assert.False(Assert.Single(timeline.Sources[0].Sequences).Ended);
    }

    private sealed class IncrementPlayer : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string path,CancellationToken token)=>Task.CompletedTask;
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void UnknownEndRemainsUnpublishedUntilThePhysicalBoundaryIsKnown()
    {
        var t=new GuidanceTimeline();var s=new SpeechTriggerScheduler();var p=new NavigationEventPlanner();
        t.Publish(p.Build("s",Now,0,[Turn("turn",100,null)],true,false,false,s));
        Assert.Empty(t.Sources[0].Sequences);Assert.Empty(s.Prepare(t,Now));Assert.Empty(s.Update(t,Now,0));
        t.Publish(p.Build("s",Now,10,[Turn("turn",90,140)],true,false,false,s));
        Assert.Single(t.Sources[0].Sequences);Assert.Single(s.Update(t,Now,0));
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NextBriefingIsFrozenAtPreviousPhysicalEndAndEnvironmentDoesNotBlockIt(bool environment)
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        NavigationManeuver[] input=environment?
            [Turn("first",100,150),new("narrow",ManeuverKind.MergeLeft,350,"lane","lane")
                {EndDistanceMeters=350,AnnouncementMode=NavigationAnnouncementMode.DistancePreview},Turn("next",600,650)]:
            [Turn("first",100,150),Turn("next",600,650)];
        var first=p.Build("s",Now,0,input,true,false,false,s);
        var cue=Assert.Single(first.Triggers,x=>x.Id.StartsWith("next@")&&x.Kind==SpeechTriggerKind.Overview);
        Assert.Equal(150,cue.AlongMeters);Assert.Equal("四百五十米后，左转",cue.Text);Assert.True(cue.Enabled);
        Assert.Contains(first.Triggers,x=>x.Id.StartsWith("next@")&&x.Id.EndsWith(":200"));
        t.Publish(first);s.Update(t,Now,0);
        var later=p.Build("s",Now,175,[Turn("next",425,475)],true,false,false,s);
        var stable=Assert.Single(later.Triggers,x=>x.Id==cue.Id);
        Assert.Equal(cue,stable);
        t.Publish(later);Assert.Contains(s.Update(t,Now,0),r=>r.Disposition==TriggerDisposition.Queued&&r.Trigger.Text==cue.Text);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void CoincidentRoundaboutExitsConsumeInOrderAndKeepTheLatestExit()
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();var t=new GuidanceTimeline();
        NavigationManeuver Exit(string id,int n)=>new(id,n==3?ManeuverKind.ExitRoundabout:ManeuverKind.PassRoundaboutExit,160,"r","r")
            {JunctionId="ring",EndDistanceMeters=300,ExecutionOnly=true,SpeechSequenceId="ring-exits",SpeechSequenceOrder=n,
                Instruction=n==3?"驶出环岛":"经过第"+n+"出口"};
        NavigationManeuver[] input=[new("enter",ManeuverKind.EnterRoundabout,100,"r","r"){JunctionId="ring",EndDistanceMeters=300},Exit("one",1),Exit("two",2),Exit("out",3)];
        t.Publish(p.Build("s",Now,0,input,true,false,false,s));s.Update(t,Now,10);
        var prepared=s.Prepare(t,Now);Assert.Contains("驶出环岛",prepared);
        t.Publish(p.Build("s",Now,140,[],true,false,false,s));
        var result=s.Update(t,Now,10);
        Assert.Equal("驶出环岛",Assert.Single(result,r=>r.Disposition==TriggerDisposition.Queued&&r.Event.SequenceId.StartsWith("ring-exits")).Trigger.Text);
        t.Publish(p.Build("s",Now,301,[],true,false,false,s));
        Assert.Equal(2,s.Update(t,Now,10).Count(r=>r.Disposition==TriggerDisposition.Ended));
    }
}
