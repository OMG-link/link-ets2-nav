using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "TrafficSignalPlayback")]
public sealed class TrafficLightRuntimeTests
{
    [Fact]
    public async Task ReminderKeepsItsQueuedSpeechWhenTheLightTurnsGreenOrLocationIsLost()
    {
        string clip=Path.GetTempFileName();
        var worker=new ControlledSpeech();
        var player=new RecordingPlayer();
        try
        {
            await using var cache=new SpeechAnnouncementQueue(worker,_=>{});
            await using var playback=new GuidancePlaybackManager(cache,player,()=>null);
            var coordinator=new GuidanceCoordinator(cache,playback);
            var runtime=new TrafficLightReminderRuntime(coordinator,new());
            var begin=DateTimeOffset.UtcNow;
            var control=new TrafficSignalControl(7,0,0,new(100,0,0),Vector3.UnitX,
                [new(new(100,0,4),Quaternion.Identity)]);
            var map=new NearbyMapSnapshot(new(),[],[],[]){TrafficSignals=new([control])};
            var path=new PrefabLanePath(7,1,2,0,0,0,0,1,1,[0],[new(100,0,0),new(130,0,0)],30);
            var navigation=new NavigationDiagnostic("test"){ReferenceLanes=[new("prefab:7:0",path,0)]};
            var stableRoute=NavigationRouteState.Empty.Accept(RouteSnapshot.Parse([new(1,100,1),new(2,0,0)],begin));
            GameDataSnapshot Sample(double seconds,SignalPhase phase=SignalPhase.Red,double speed=0)
            {
                var now=begin.AddSeconds(seconds);
                return new(new(90,0,0,.75,speed,100,true,false,1,now),RouteSnapshot.Parse([new(1,100,1),new(2,0,0)],now),
                    RouteAvailability.Unknown,"s",true){NavigationRoute=stableRoute,TrafficSignals=new(now,[new(1,new(100,0,4),Quaternion.Identity,phase,1.4f-(float)seconds)])};
            }
            runtime.Process(Sample(0),map,navigation,stableRoute,begin);
            runtime.Process(Sample(.2),map,navigation,stableRoute,begin.AddSeconds(.2));
            runtime.Process(Sample(.4),map,navigation,stableRoute,begin.AddSeconds(.4));
            Assert.Equal(TrafficLightReminderRuntime.Text,Assert.Single(playback.Pending).Text);
            runtime.Process(Sample(.6,SignalPhase.Green),map,navigation,stableRoute,begin.AddSeconds(.6));
            runtime.Suspend(Sample(.8),begin.AddSeconds(.8),"Location unavailable");
            Assert.Equal(TrafficLightReminderRuntime.Text,Assert.Single(playback.Pending).Text);
            Assert.False(player.Played.Task.IsCompleted);
            worker.Ready.SetResult(clip);
            Assert.Equal(clip,await player.Played.Task.WaitAsync(TimeSpan.FromSeconds(5),TestContext.Current.CancellationToken));
            Assert.Empty(playback.Pending);
        }
        finally{File.Delete(clip);}
    }
    [Fact]
    public async Task SameGoalReplanReevaluatesTheSameLightFromFreshObservations()
    {
        await using var playback=new GuidancePlaybackManager(null,new RecordingPlayer(),()=>null);
        var guidance=new GuidanceCoordinator(playback:playback);
        using var navigationRuntime=new NavigationRuntime(guidance:guidance);
        var lights=new TrafficLightReminderRuntime(guidance,new());
        var host=new NavigationHostSession(guidance,navigationRuntime,lights,new GameSnapshotStore());
        var control=new TrafficSignalControl(7,0,0,new(100,0,0),Vector3.UnitX,
            [new(new(100,0,4),Quaternion.Identity)]);
        var map=new NearbyMapSnapshot(new(),[],[],[]){TrafficSignals=new([control])};
        var path=new PrefabLanePath(7,1,2,0,0,0,0,1,1,[0],[new(100,0,0),new(130,0,0)],30);
        var navigation=new NavigationDiagnostic("test"){ReferenceLanes=[new("prefab:7:0",path,0)]};
        var begin=DateTimeOffset.UnixEpoch;
        bool Step(double seconds,ulong middle)
        {
            var now=begin.AddSeconds(seconds);
            var route=RouteSnapshot.Parse([new(1,300,30),new(middle,150,15),new(9,0,0)],now);
            var frame=new GameDataSnapshot(new(90,0,0,.75,0,250,true,false,1,now),route,route.Availability,"s",true)
            {TrafficSignals=new(now,[new(1,new(100,0,4),Quaternion.Identity,SignalPhase.Green,10-(float)seconds)])};
            host.Observe(frame,now,null,processJourney:false);
            var queued=lights.Process(frame,map,navigation,guidance.CurrentRoute,now).Queued;
            guidance.Tick(frame,now);
            return queued;
        }

        Assert.False(Step(0,2));
        Assert.True(Step(.4,2));
        var old=Assert.Single(playback.Pending);
        Assert.False(Step(.5,3));
        Assert.Empty(playback.Pending);
        Assert.True(Step(.9,3));
        Assert.Equal(old.EventId,Assert.Single(playback.Pending).EventId);
        Assert.False(Step(1,3));
        Assert.Single(playback.Pending);
    }

    private sealed class ControlledSpeech : ISpeechSynthesizer
    {
        internal readonly TaskCompletionSource<string> Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> SynthesizeAsync(string text,CancellationToken token)=>Ready.Task.WaitAsync(token);
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }

    private sealed class RecordingPlayer : IGuidanceAudioPlayer
    {
        internal readonly TaskCompletionSource<string> Played=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PlayAsync(string file,CancellationToken token)
        {
            Played.SetResult(file);
            return Task.CompletedTask;
        }
    }
}
