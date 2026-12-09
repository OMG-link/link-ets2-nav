using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

public sealed partial class SpeechSequenceLifecycleTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void UnknownEndRemainsUnpublishedUntilThePhysicalBoundaryIsKnown()
    {
        var t=new GuidanceTimeline();var s=new SpeechTriggerScheduler();var p=new NavigationEventPlanner();
        t.Publish(p.Build("s","r",Now,0,[Turn("turn",100,null)],true,false,false,s));
        Assert.Empty(t.Sources[0].Sequences);Assert.Empty(s.Prepare(t,Now));Assert.Empty(s.Update(t,Now,0));
        t.Publish(p.Build("s","r",Now,10,[Turn("turn",90,140)],true,false,false,s));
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
        var first=p.Build("s","r",Now,0,input,true,false,false,s);
        var cue=Assert.Single(first.Triggers,x=>x.Id.StartsWith("next@")&&x.Kind==SpeechTriggerKind.Overview);
        Assert.Equal(150,cue.AlongMeters);Assert.Equal("四百五十米后，左转。",cue.Text);Assert.True(cue.Enabled);
        Assert.Contains(first.Triggers,x=>x.Id.StartsWith("next@")&&x.Id.EndsWith(":200"));
        t.Publish(first);s.Update(t,Now,0);
        var later=p.Build("s","r",Now,175,[Turn("next",425,475)],true,false,false,s);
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
        t.Publish(p.Build("s","r",Now,0,input,true,false,false,s));s.Update(t,Now,10);
        var prepared=s.Prepare(t,Now);Assert.Contains("驶出环岛。",prepared);
        t.Publish(p.Build("s","r",Now,140,[],true,false,false,s));
        var result=s.Update(t,Now,10);
        Assert.Equal("驶出环岛。",Assert.Single(result,r=>r.Disposition==TriggerDisposition.Queued&&r.Event.SequenceId.StartsWith("ring-exits")).Trigger.Text);
        t.Publish(p.Build("s","r",Now,301,[],true,false,false,s));
        Assert.Equal(2,s.Update(t,Now,10).Count(r=>r.Disposition==TriggerDisposition.Ended));
    }
}
