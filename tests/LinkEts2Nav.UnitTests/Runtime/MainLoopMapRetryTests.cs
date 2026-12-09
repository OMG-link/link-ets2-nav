using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;

public sealed partial class MainLoopMapRetryTests
{
    private static readonly MapObjectKey Needed=new(MapObjectKind.Item,99);
    private static NearbyMapSnapshot Window(bool ready=false)
    {
        var map=new TruckLib.ScsMap.Map();if(ready)map.MapItems.Add(Needed.Uid,new Road{Uid=Needed.Uid});
        return new(map,[],[],[]){NativeGraph=new([])};
    }
    private static MapQueryResult<int> Read(MapRetryContext context)=>context.Contains(Needed)?MapQueryResult<int>.Ready(7):
        MapQueryResult<int>.Unavailable(new MissingMapObjects([Needed],"native item"));
    [Trait("Group", "Runtime")]
    [Fact]
    public void ReadyCallbacksRunSeriallyAfterWindowAdoptionOnTheCallingLoop()
    {
        var owner=new MapRetryCoordinator();owner.Adopt(Window(),1);int calls=0;
        using var handle=owner.Query("one",context=>{calls++;return Read(context);}).Retry!;
        Assert.Equal(1,calls);owner.Adopt(Window(),2);Assert.Equal(1,calls);
        int loop=Environment.CurrentManagedThreadId;
        using var other=owner.Query("two",context=>
        {Assert.Equal(loop,Environment.CurrentManagedThreadId);return Read(context);}).Retry!;
        var ready=Window(true);owner.Adopt(ready,3);Assert.Equal(2,calls);Assert.Equal(7,handle.Capture().Result.Value);
        Assert.True(other.Capture().Result.IsSuccess);
        Assert.Null(owner.Query("ready",Read).Retry);
        owner.Adopt(ready,3);Assert.Equal(2,calls);
    }
    [Trait("Group", "Runtime")]
    [Fact]
    public void CancellationAndRouteScopeResetInvalidateWaitingLeases()
    {
        var owner=new MapRetryCoordinator();owner.Adopt(Window(),1);
        using var cancel=new CancellationTokenSource();using var handle=owner.Query("cancel",Read,cancel.Token).Retry!;
        cancel.Cancel();Assert.False(handle.Capture().Active);
        using var old=owner.Query("old",Read).Retry!;owner.Reset(false);Assert.False(old.Capture().Active);
        using var current=owner.Query("current",Read).Retry!;owner.Adopt(Window(true),2);Assert.True(current.Capture().Result.IsSuccess);
    }
    [Trait("Group", "Runtime")]
    [Fact]
    public void OneArrivingKeyRefreshesTheKnownLocalValueWithoutWaitingForDistantKeys()
    {
        var owner=new MapRetryCoordinator();owner.Adopt(Window(),1);int calls=0;
        MapObjectKey[] keys=[Needed,new(MapObjectKind.Item,100)];
        using var handle=owner.Query("partial",context=>
        {
            calls++;var missing=keys.Where(k=>!context.Contains(k)).ToArray();
            return new MapQueryResult<int>(2-missing.Length,missing.Length==0?null:new MissingMapObjects(missing,"partial"));
        }).Retry!;
        var ready=Window(true);owner.Adopt(ready,2);
        Assert.Equal(2,calls);Assert.Equal(1,handle.Capture().Result.Value);
        Assert.Equal([keys[1]],Assert.IsType<MissingMapObjects>(handle.Capture().Result.Issue).Keys);
        owner.Adopt(ready,2);Assert.Equal(2,calls);
    }
    [Trait("Group", "Runtime")]
    [Fact]
    public void ACallbackFailureIsAnOriginalMainLoopFailureWithoutBackgroundDowngrade()
    {
        var owner=new MapRetryCoordinator();owner.Adopt(Window(),1);var failure=new IOException("query defect");
        using var handle=owner.Query<int>("fault",c=>c.Contains(Needed)?throw failure:Read(c)).Retry!;
        Assert.Same(failure,Assert.Throws<IOException>(()=>owner.Adopt(Window(true),2)));
    }
#if DEBUG
    [Trait("Group", "Runtime")]
    [Fact]
    public void AlreadyLoadedDependenciesAreOnlyAContractAssertion()
    {
        var owner=new MapRetryCoordinator();owner.Adopt(Window(true),1);
        Assert.Throws<NavigationContractException>(()=>owner.Query<int>("invalid",_=>MapQueryResult<int>.Unavailable(new MissingMapObjects([Needed],"invalid"))));
    }
#endif
}
