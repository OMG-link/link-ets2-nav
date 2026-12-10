using System.Numerics;
using System.Threading.Channels;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group","RouteGeometry")]
public sealed class NavigationRouteCacheTests
{
    private static NavigationRouteState Initial(params ulong[] nodes)
        =>NavigationRouteState.Empty.Accept(Snapshot(nodes));

    private static RouteSnapshot Snapshot(params ulong[] nodes)
        =>RouteSnapshot.Parse(nodes.Select((uid,index)=>new RouteNode(uid,(nodes.Length-index-1)*100,0)),DateTimeOffset.UtcNow);

    [Fact]
    public async Task AdvancingThePointerReusesAnInFlightPreparationAndRestoringTheTailKeepsThePlan()
    {
        using var data=new GameDataManager(new DiskFileSystem());
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token=timeout.Token;
        var completed=Channel.CreateUnbounded<long>();
        var started=Channel.CreateUnbounded<NavigationRouteState>();
        using var release=new SemaphoreSlim(0);
        using var cache=new NavigationRouteCache(data,"",version=>completed.Writer.TryWrite(version),(route,cancellation)=>
        {
            started.Writer.TryWrite(route);
            release.Wait(cancellation);
            return Loaded(route);
        });

        var full=Initial(1,2,3,4);
        var advanced=full.Accept(Snapshot(2,3,4));
        Assert.Null(cache.Resolve(full,"session",0));
        Assert.Same(full,await started.Reader.ReadAsync(token));
        Assert.Null(cache.Resolve(advanced,"session",0));
        release.Release();
        Assert.Equal(0,await completed.Reader.ReadAsync(token));
        var covered=Assert.IsType<LoadedNavigationRoute>(cache.Resolve(advanced,"session",0));
        Assert.Same(full,covered.Source);
        Assert.False(started.Reader.TryRead(out _));

        var shortWindow=advanced.Accept(Snapshot(2,3) with{MayBeTruncated=true});
        var restored=shortWindow.Accept(Snapshot(2,3,4));
        Assert.Equal(full.ContinuityGeneration,restored.ContinuityGeneration);
        Assert.NotEqual(shortWindow.GeometryGeneration,restored.GeometryGeneration);
        Assert.Null(cache.Resolve(restored,"session",0));
        Assert.Same(restored,await started.Reader.ReadAsync(token));
        release.Release();
        Assert.Equal(0,await completed.Reader.ReadAsync(token));
        Assert.Same(restored,cache.Resolve(restored,"session",0)!.Source);
    }

    [Fact]
    public async Task OldPreparationWakesTheStationaryReplanAndCannotSupplyItsEstimate()
    {
        using var data=new GameDataManager(new DiskFileSystem());
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token=timeout.Token;
        var completed=Channel.CreateUnbounded<long>();
        var started=Channel.CreateUnbounded<(NavigationRouteState Route,CancellationToken Token)>();
        using var release=new SemaphoreSlim(0);
        var old=Initial(1,2,3);
        var replacement=old.Accept(Snapshot(2,3,4));
        using var cache=new NavigationRouteCache(data,"",version=>completed.Writer.TryWrite(version),(route,cancellation)=>
        {
            started.Writer.TryWrite((route,cancellation));
            // Simulate an archive read already inside a non-interruptible operation.
            release.Wait(token);
            return Loaded(route);
        });
        try
        {
            Assert.Null(cache.Resolve(old,"session",0));
            var oldRead=await started.Reader.ReadAsync(token);
            Assert.Same(old,oldRead.Route);
            Assert.Null(cache.Resolve(replacement,"session",1));
            Assert.True(oldRead.Token.IsCancellationRequested);
            release.Release();
            while(await completed.Reader.ReadAsync(token)!=1) { }
            Assert.Null(cache.Resolve(replacement,"session",1));
            Assert.Same(replacement,(await started.Reader.ReadAsync(token)).Route);
            release.Release();
            Assert.Equal(1,await completed.Reader.ReadAsync(token));
            var ready=Assert.IsType<LoadedNavigationRoute>(cache.Resolve(replacement,"session",1));
            Assert.Null(ready.Estimate(old));
            Assert.True(ready.Estimate(replacement)!.Ready);
        }
        finally { release.Release(); }
    }

    private static LoadedNavigationRoute Loaded(NavigationRouteState route)
    {
        var map=new TruckLib.ScsMap.Map();
        var nodes=route.FullRoute.Nodes.Skip(route.CurrentNodeIndex).ToArray();
        var first=Road.Add(map,Vector3.Zero,new(0,0,100),default);
        var roads=new List<Road>{first};
        for(int i=2;i<nodes.Length;i++)roads.Add(roads[^1].Append(new(0,0,i*100)));
        var actual=roads.Select(road=>road.Node).Append(roads[^1].ForwardNode).ToArray();
        foreach(var node in actual)map.Nodes.Remove(node.Uid);
        for(int i=0;i<actual.Length;i++)
        {
            actual[i].Uid=nodes[i].Uid;
            map.Nodes.Add(actual[i].Uid,actual[i]);
        }
        return new(route,map,new(map,(_,_)=>new(80,"test")));
    }
}
