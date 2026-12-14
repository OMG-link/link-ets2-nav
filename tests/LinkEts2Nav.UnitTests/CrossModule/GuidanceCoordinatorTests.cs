using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Map;
using System.Numerics;
namespace LinkEts2Nav.UnitTests;
public sealed partial class GuidanceCoordinatorTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "TrafficRulePlayback")]
    [Fact]
    public void CameraPassageAndRenewedApproachCreateANewOrdinaryEventEncounter()
    {
        var c=new GuidanceCoordinator();var engine=new CameraWarningEngine();var queued=new List<QueuedGuidanceSpeech>();c.Queued+=queued.Add;
        void Step(double distance,CameraApproach approach)
        {
            var snapshot=new WarningSnapshot("s",true,true,Now,[new("camera",approach,Math.Abs(distance),distance)]);
            var plans=engine.GetPlans(snapshot,Now);
            c.PublishLandmarks(snapshot,plans,engine.PassedEncounters,observations:Cameras);c.Tick(Data(),Now);
        }
        Step(600,CameraApproach.RouteAhead);Assert.Empty(queued);
        Step(490,CameraApproach.RouteAhead);Step(190,CameraApproach.RouteAhead);Assert.Equal(2,queued.Count);
        Step(-10,CameraApproach.Behind);Step(-60,CameraApproach.Behind);Step(60,CameraApproach.RouteAhead);
        Assert.Equal(3,queued.Count);Assert.NotEqual(queued[1].EventId,queued[2].EventId);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "ManeuverPlayback")]
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task ReplanUsesLatestEstimateAndCooldownStartsAtPlayback(bool startFirst,bool timeout)
    {
        var clock=new PlaybackClock();
        var player=new ReplanPlayer();
        bool ready=false;
        await using var playback=new GuidancePlaybackManager(null,player,()=>ready?"cue.wav":null,clock:clock);
        var guidance=new GuidanceCoordinator(playback:playback)
        {
            JourneyEstimateProvider=frame=>new(frame.FullRoute.Nodes[^1].Uid*1000,60,null)
        };
        GameDataSnapshot Frame(int seconds,ulong goal)
        {
            var at=Now.AddSeconds(seconds);
            return Data() with {Vehicle=Data().Vehicle! with {ReceivedAt=at},
                Route=RouteSnapshot.Parse([new(1,500,50),new(goal,0,0)],at),RouteAvailability=RouteAvailability.Available};
        }
        void Step(int seconds,ulong goal)
        {
            var frame=Frame(seconds,goal);
            guidance.BeginFrame();
            guidance.Observe(frame,frame.Vehicle!.ReceivedAt);
            guidance.Tick(frame,frame.Vehicle.ReceivedAt);
        }

        Step(0,2);
        Step(1,3);
        Assert.Equal(NavigationJourneyPrompts.Format(NavigationJourneyNoticeKind.Replanned,3000,60),
            Assert.Single(playback.Pending).Text);

        if(startFirst)
        {
            ready=true;
            playback.ApplyBatch([],true,null);
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(4),TestContext.Current.CancellationToken);
            // Read the queue after the worker records the first playback timestamp.
            Assert.Empty(playback.Pending);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        Step(2,4);
        Assert.Equal(2,guidance.RoutePlanVersion);
        if(!startFirst)
        {
            Assert.Equal(NavigationJourneyPrompts.Format(NavigationJourneyNoticeKind.Replanned,4000,60),
                Assert.Single(playback.Pending).Text);
            return;
        }
        Assert.Empty(playback.Pending);

        playback.ApplyBatch([],false,null);
        if(timeout)player.Completion.SetException(new TimeoutException("old cue"));
        else player.Completion.SetResult();
        clock.Advance(TimeSpan.FromSeconds(4));
        Step(6,5);
        Assert.Equal(3,guidance.RoutePlanVersion);
        await player.NextStarted.Task.WaitAsync(TimeSpan.FromSeconds(4),TestContext.Current.CancellationToken);
        Assert.DoesNotContain(playback.RecentPlayback,r=>r.RequestedText==NavigationJourneyPrompts.Format(
            NavigationJourneyNoticeKind.Replanned,3000,60));
        Assert.Equal(NavigationJourneyPrompts.Format(NavigationJourneyNoticeKind.Replanned,5000,60),
            guidance.LastQueued(NavigationJourneyTracker.Source));
    }
}
