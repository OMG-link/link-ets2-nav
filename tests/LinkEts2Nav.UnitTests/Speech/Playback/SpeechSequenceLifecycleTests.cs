using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

public sealed partial class SpeechSequenceLifecycleTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.Parse("2026-11-12T00:00:00Z");
    private static NavigationManeuver Turn(string id,double start,double? end)=>new(id,ManeuverKind.TurnLeft,start,"in","out")
        {JunctionId=id,EndDistanceMeters=end};
    private static GuidanceSourcePlan Plan(double player)=>new("navigation","s",player,true,Now,
        [GuidanceTestSeries.Route("event",150,[new("event",100,"turn")],
            [new("500","event",SpeechTriggerKind.Advance,-400,"500"){SequenceOrder=-500},
            new("execute","event",SpeechTriggerKind.Execution,80,"turn"){SequenceOrder=0,Priority=0}])])
        {CoordinateFrame="f"};

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public void EndIsStrictlyAfterTheBoundaryAndConsumedPointsDoNotResurrect()
    {
        var t=new GuidanceTimeline();var s=new SpeechTriggerScheduler();
        t.Publish(Plan(0));Assert.Equal("500",Assert.Single(s.Update(t,Now,0)).Trigger.Text);
        t.Publish(Plan(150));Assert.Equal("turn",Assert.Single(s.Update(t,Now,0)).Trigger.Text);
        t.Publish(Plan(151));Assert.Equal(TriggerDisposition.Ended,Assert.Single(s.Update(t,Now,0)).Disposition);
        t.Publish(Plan(200));Assert.Empty(s.Update(t,Now,0));Assert.Empty(s.Prepare(t,Now));
    }

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public void AFrameCrossingAllPointsEndsAfterItsEarlierTriggers()
    {
        var t=new GuidanceTimeline();var s=new SpeechTriggerScheduler();t.Publish(Plan(200));
        var result=s.Update(t,Now,0);Assert.Equal(TriggerDisposition.Ended,result[^1].Disposition);
        Assert.DoesNotContain(result,r=>r.Disposition==TriggerDisposition.Queued);
    }

    private sealed class NoPlayer:IGuidanceAudioPlayer
    {public int Started;public Task PlayAsync(string path,CancellationToken token){Interlocked.Increment(ref Started);return Task.CompletedTask;}}
    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task AnActiveAtomicBatchCannotStartAnItemWhoseEndWasCrossedInThatBatch()
    {
        var player=new NoPlayer();await using var manager=new GuidancePlaybackManager(null,player,()=>"ready.wav");
        var finished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Played+=s=>{if(s.Text=="fresh")finished.TrySetResult();};
        manager.ApplyBatch(GuidanceTestSeries.Due(new("navigation","old","old",0,0,"old")),false,null);
        manager.BeginUpdate();
        manager.ApplyBatch(GuidanceTestSeries.Due(new("navigation","old","old",0,0,"old"),ended:true),true,null);
        manager.ApplyBatch(GuidanceTestSeries.Due(new("navigation","fresh","fresh",0,0,"fresh")),true,null);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3),TestContext.Current.CancellationToken);
        Assert.Equal(1,player.Started);
    }
    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task BatchEndRemovesPendingBeforePlaybackCanStartAndEventWithdrawalDoesNotEraseASharedSeries()
    {
        var player=new NoPlayer();await using var manager=new GuidancePlaybackManager(null,player,()=>"ready.wav");
        manager.ApplyBatch(GuidanceTestSeries.Due(new("navigation","first","one",1,0,"one"){SpeechSequenceId="exits"}),false,null);
        manager.ApplyBatch(GuidanceTestSeries.Due(new("navigation","last","two",2,0,"two"){SpeechSequenceId="exits"}),false,null);
        manager.Withdraw("navigation",["first"]);Assert.Equal("two",Assert.Single(manager.Pending).Text);
        manager.ApplyBatch(GuidanceTestSeries.Due(new("navigation","entry","entry",0,10,"entry")),false,null);Assert.Equal(2,manager.Pending.Count);
        manager.ApplyBatch(GuidanceTestSeries.Due(new("navigation","last","two",2,0,"two"){SpeechSequenceId="exits"},ended:true),false,null);
        Assert.Equal("entry",Assert.Single(manager.Pending).Text);Assert.Equal(0,player.Started);
    }


}
