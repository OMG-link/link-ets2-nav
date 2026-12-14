using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
public sealed partial class NavigationRuntimeTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    private static (NearbyMapSnapshot Map,RouteSnapshot Route) Scene()
    {
        var map=new TruckLib.ScsMap.Map();
        var incoming=Road.Add(map,new(0,0,0),new(0,0,700),default);
        var right=Road.Add(map,new(-30,0,730),new(-600,0,730),default);
        var straight=Road.Add(map,new(0,0,760),new(0,0,1300),default);
        RouteEdge[] links=[
            new("prefab:ABC:0:1",incoming.ForwardNode.Uid,right.Node.Uid,
                [new(0,0,700),new(0,0,710),new(-10,0,725),new(-30,0,730)]) { Junction = new(2, 2, 1),NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=-Vector3.UnitX },
            new("prefab:ABC:0:2",incoming.ForwardNode.Uid,straight.Node.Uid,[new(0,0,700),new(0,0,760)]) { Junction = new(2, 2, 1),NativeEntryTangent=Vector3.UnitZ,NativeExitTangent=Vector3.UnitZ }];
        var route=RouteSnapshot.Parse([new(incoming.Node.Uid,1300,60),
            new(incoming.ForwardNode.Uid,600,30),new(right.Node.Uid,570,28),new(right.ForwardNode.Uid,0,0)],Now);
        return(new(map,[],[],[]){PrefabPaths=links},route);
    }
    private static GameDataSnapshot Data(RouteSnapshot route,float z,RouteAvailability availability=RouteAvailability.Available,
        bool paused=false,bool stale=false,double speed=20)=>new(
        new(0,0,z,.5,speed,1000,true,paused,1,stale?Now.AddSeconds(-3):Now),
        route,availability,"session",!paused){NavigationRoute=NavigationRouteState.Empty.Accept(route)};
    private static NavigationRuntime ObserveDiagnostics(Action cue,Action<string>? log=null)=>new(log:line=>
    {
        if(line.StartsWith("Navigation instruction:",StringComparison.Ordinal))cue();
        log?.Invoke(line);
    });

    private sealed class NeverReadyPlayer : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file, CancellationToken cancellationToken) => throw new InvalidOperationException("No playback was expected.");
    }

    private sealed class DelayedSynth : ISpeechSynthesizer
    {
        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<string> SynthesizeAsync(string text, CancellationToken token)
        {
            Started.TrySetResult(text);
            return await Result.Task.WaitAsync(token);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailedSynth : ISpeechSynthesizer
    {
        public readonly IOException Failure=new("test synthesis failure");
        public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> SynthesizeAsync(string text, CancellationToken token)
        {Started.TrySetResult();return Result.Task.WaitAsync(token);}
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }



    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(-.0006,false)]
    [InlineData(0,false)]
    [InlineData(-.5,true)]
    public void StationaryVelocityNoiseDoesNotSuspendNavigationButRealReverseDoes(double speed,bool suspend)
    {
        var scene=Scene();var data=Data(scene.Route,500);
        data=data with{Vehicle=data.Vehicle! with{SpeedMetersPerSecond=speed}};
        var result=new NavigationRuntime().ProcessFrame(data,scene.Map,Now).Navigation!;
        Assert.Equal(suspend,result.Next is null);
    }

    private sealed class CallbackPlayer(Action<string> callback):IGuidanceAudioPlayer
    {public Task PlayAsync(string path,CancellationToken token){callback(path);return Task.CompletedTask;}}

    [Trait("Group", "Runtime")]
    [Fact]
    public void MissingNavigationPauseAndStalePoseNeverAnnounce()
    {
        var scene=Scene();var calls=0;
        var runtime=ObserveDiagnostics(()=>calls++);
        Assert.Null(runtime.ProcessFrame(Data(scene.Route,500,RouteAvailability.None),scene.Map,Now).Navigation!.Next);
        Assert.Null(runtime.ProcessFrame(Data(scene.Route,500,paused:true),scene.Map,Now).Navigation!.Next);
        Assert.Null(runtime.ProcessFrame(Data(scene.Route,500,stale:true),scene.Map,Now).Navigation!.Next);
        Assert.Equal(0,calls);
    }

}
