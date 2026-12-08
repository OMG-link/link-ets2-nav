using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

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
            var navigation=new NavigationDiagnostic("test"){LaneRoute=new([new("prefab:7:0",path,0)],[],true,null)};
            GameDataSnapshot Sample(double seconds,SignalPhase phase=SignalPhase.Red,double speed=0)
            {
                var now=begin.AddSeconds(seconds);
                return new(new(90,0,0,.75,speed,100,true,false,1,now),RouteSnapshot.Parse([new(1,100,1),new(2,0,0)],now),
                    RouteAvailability.Available,"s",true){TrafficSignals=new(now,[new(1,new(100,0,4),Quaternion.Identity,phase,1.4f-(float)seconds)])};
            }
            runtime.Process(Sample(0),map,navigation,begin);
            runtime.Process(Sample(.2),map,navigation,begin.AddSeconds(.2));
            runtime.Process(Sample(.4),map,navigation,begin.AddSeconds(.4));
            Assert.Equal(TrafficLightReminderRuntime.Text,Assert.Single(playback.Pending).Text);
            runtime.Process(Sample(.6,SignalPhase.Green),map,navigation,begin.AddSeconds(.6));
            runtime.Suspend(Sample(.8),begin.AddSeconds(.8),"Location unavailable");
            Assert.Equal(TrafficLightReminderRuntime.Text,Assert.Single(playback.Pending).Text);
            Assert.False(player.Played.Task.IsCompleted);
            worker.Ready.SetResult(clip);
            Assert.Equal(clip,await player.Played.Task.WaitAsync(TimeSpan.FromSeconds(5),TestContext.Current.CancellationToken));
            Assert.Empty(playback.Pending);
        }
        finally{File.Delete(clip);}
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
