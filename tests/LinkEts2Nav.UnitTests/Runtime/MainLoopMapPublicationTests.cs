using System.Numerics;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
public sealed partial class MainLoopMapPublicationTests
{
    private sealed class Backend(Func<Vector3,CancellationToken,NearbyMapSnapshot> read):IMapScanBackend
    {public NearbyMapSnapshot Read(Vector3 position,CancellationToken token)=>read(position,token);public void Dispose(){}}
    private static async Task Wait(Func<bool> condition)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while(!condition())await Task.Delay(5,timeout.Token);
    }
    [Trait("Group", "Runtime")]
    [Fact]
    public async Task ReturningToTheWindowAlreadyBeingReadCancelsTheSupersededQueuedPlacement()
    {
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();int reads=0;
        await using var scanner=new BackgroundMapScanner(_=>new Backend((_,token)=>
        {Interlocked.Increment(ref reads);entered.Set();release.Wait(token);return new(new(),[],[],[]);}));
        var now=DateTimeOffset.UtcNow;scanner.Request(new("r","s","",[],Vector3.Zero),now);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(4),TestContext.Current.CancellationToken));
        try
        {
            Assert.True(scanner.Request(new("r","s","",[],new(100,0,0)),now.AddSeconds(1)));
            Assert.False(scanner.Request(new("r","s","",[],Vector3.Zero),now.AddSeconds(2)));
        }
        finally{release.Set();}
        await Wait(()=>!scanner.Capture().IsScanning);scanner.AdoptReady();Assert.Equal(1,reads);
    }
    [Trait("Group", "Runtime")]
    [Fact]
    public async Task AQueuedNearbyWindowSurvivesTheFollowingRouteScanIoFailureWithoutHidingTheError()
    {
        var nearby=new NearbyMapSnapshot(new(),[],[],[]);int reads=0;
        await using var scanner=new BackgroundMapScanner(_=>new Backend((_,_)=>Interlocked.Increment(ref reads)==1?nearby:throw new IOException("route file unavailable")));
        var route=RouteSnapshot.Parse([new(10,100,0),new(20,0,0)],DateTimeOffset.UtcNow);
        scanner.Request(new("r","s","",[],Vector3.Zero){Route=NavigationRouteState.Empty.Accept(route)},DateTimeOffset.UtcNow);
        await Wait(()=>scanner.Capture().Error is not null);
        var adopted=scanner.AdoptReady();Assert.Same(nearby.Map,adopted.Map!.Map);Assert.Contains("route file unavailable",adopted.Error);
    }

}
