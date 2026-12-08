using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed class BackgroundMapScannerTests
{
    private static MapScanRequest Request(string session = "session", string resource = "resource", float x = 0)
        => new(resource, session, "game", [], new(x, 0, 0));
    private static NearbyMapSnapshot Map(string id)
        => new(new TruckLib.ScsMap.Map(), [new CameraObservation(id, default, default, Vector3.UnitX, false, "", "")], [], []);
    private sealed class Backend(Func<Vector3, CancellationToken, NearbyMapSnapshot> read, Action? dispose = null,RouteJourneyEstimator? estimator=null) : IMapScanBackend
    {
        public NearbyMapSnapshot Read(Vector3 position, CancellationToken cancellationToken) => read(position, cancellationToken);
        public void Dispose() => dispose?.Invoke();
        public RouteJourneyEstimator? JourneyEstimator=>estimator;
    }
    private static async Task WaitFor(Func<bool> predicate)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        while (!predicate()) await Task.Delay(5, timeout.Token);
    }

    private sealed class RouteBackend(Func<MapScanRequest, CancellationToken, NearbyMapSnapshot> read) : IMapScanBackend
    {
        public NearbyMapSnapshot Read(Vector3 p, CancellationToken token) => throw new InvalidOperationException();
        public NearbyMapSnapshot Read(MapScanRequest request, CancellationToken token) => read(request, token);
        public void Dispose() { }
    }
    [Fact]
    public async Task PublishesNearbyBeforeSlowRouteExpansionAndPositionUpdateQueuesTheReroute()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var near = Map("near"); var updated = Map("new-route");
        await using var scanner = new BackgroundMapScanner(_ => new RouteBackend((request, token) =>
        {
            if (request.Route is null) return near;
            if (request.Route.Revision == "old") { started.TrySetResult(); release.Wait(token); return Map("old"); }
            return updated;
        }), TestContext.Current.CancellationToken);
        var now=DateTimeOffset.UtcNow;
        var route=new RouteSnapshot([new(1,0,0)],"old",RouteAvailability.Available,now);
        scanner.Request(Request() with { Route=route, NavigationRemainingMeters=10000 },now);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8),TestContext.Current.CancellationToken);
        try
        {
            Assert.Same(near.Map,scanner.AdoptReady().Map?.Map);
            Assert.True(scanner.AdoptReady().IsScanning);
            // Same position/time must not suppress a changed route.
            Assert.True(scanner.Request(Request(x:50) with{Route=route with{Revision="new",Nodes=[new(2,0,0)]}},now));
        }
        finally { release.Set(); }
        await WaitFor(()=>ReferenceEquals(updated.Map,scanner.AdoptReady().Map?.Map));
        Assert.Equal(3,scanner.AdoptReady().Revision); // nearby + completed old coverage + new route; only route waits are reset.
    }

    [Fact]
    public async Task ReplanKeepsThePublishedMapAndRejectsOldWaitsAndScanResults()
    {
        using var release=new ManualResetEventSlim();
        var oldScan=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published=Map("published");
        var stale=Map("stale");
        var fresh=Map("new");
        var needed=new MapObjectKey(MapObjectKind.Item,99);
        stale.Map.MapItems.Add(needed.Uid,new TruckLib.ScsMap.Road{Uid=needed.Uid});
        fresh.Map.MapItems.Add(needed.Uid,new TruckLib.ScsMap.Road{Uid=needed.Uid});
        var token=TestContext.Current.CancellationToken;
        await using var scanner=new BackgroundMapScanner(_=>new Backend((position,cancellation)=>
        {
            if(position.X==0)return published;
            if(position.X==50)
            {
                oldScan.TrySetResult();
                release.Wait(cancellation);
                return stale;
            }
            return fresh;
        }),token);
        var now=DateTimeOffset.UtcNow;
        Assert.True(scanner.Request(Request(),now));
        await WaitFor(()=>scanner.AdoptReady().Map is not null);
        int oldCalls=0;
        MapQueryResult<int> Query(MapRetryContext context) => context.Contains(needed)
            ? MapQueryResult<int>.Ready(1) : MapQueryResult<int>.Unavailable(new MissingMapObjects([needed],"missing item"));
        using var prior=scanner.Retries.Query("old",context=>{oldCalls++;return Query(context);}).Retry!;
        Assert.True(scanner.Request(Request(x:50),now));
        await oldScan.Task.WaitAsync(TimeSpan.FromSeconds(4),token);
        try
        {
            scanner.Replan(1);
            Assert.False(prior.Capture().Active);
            Assert.Same(published.Map,scanner.Capture().Map?.Map);
            scanner.RefreshRoute(Request().ResourceId,planVersion:0);
            using var current=scanner.Retries.Query("new",Query).Retry!;
            Assert.True(scanner.Request(Request(x:100) with {RouteGeneration=1},now));
            release.Set();
            await WaitFor(()=>ReferenceEquals(fresh.Map,scanner.AdoptReady().Map?.Map));
            Assert.Equal(1,oldCalls);
            Assert.True(current.Capture().Result.IsSuccess);
            Assert.Equal(2,scanner.Capture().Revision);
        }
        finally {release.Set();}
    }

    [Fact]
    public async Task SectorParseFailureFaultsTheWorkerInsteadOfBecomingARetryableIoError()
    {
        var failure = new MapSectorReadException(new Dictionary<TruckLib.ScsMap.SectorCoordinate, string>
        {
            [new(1, 2)] = "InvalidDataException: truncated sector"
        });
        var scanner = new BackgroundMapScanner(_ => new Backend((_, _) => throw failure));
        try
        {
            Assert.True(scanner.Request(Request(), DateTimeOffset.UtcNow));
            await WaitFor(() =>
            {
                try { scanner.ThrowIfFaulted(); return scanner.AdoptReady().Error is not null; }
                catch (MapSectorReadException error) { Assert.Same(failure, error); return true; }
            });
            Assert.Same(failure, Assert.Throws<MapSectorReadException>(() => scanner.ThrowIfFaulted()));
            Assert.Null(scanner.AdoptReady().Map);
            Assert.Null(scanner.AdoptReady().Error);
        }
        finally
        {
            Assert.Same(failure, await Assert.ThrowsAsync<MapSectorReadException>(() => scanner.DisposeAsync().AsTask()));
        }
    }

    [Fact]
    public async Task PreparedJourneyMetadataIsPublishedBeforeAnyNearbyMapRead()
    {
        var estimator=new RouteJourneyEstimator(new TruckLib.ScsMap.Map(),(_,_)=>new(80,"test"));
        await using var scanner=new BackgroundMapScanner(_=>new Backend((_,_)=>throw new InvalidOperationException("No map scan should run."),estimator:estimator));
        Assert.True(scanner.Prepare(Request(),DateTimeOffset.UtcNow));
        await WaitFor(()=>scanner.AdoptReady().IsPrepared);
        Assert.Null(scanner.AdoptReady().Map);Assert.Same(estimator,scanner.AdoptReady().JourneyEstimator);
    }
    [Fact]
    public async Task InitialMapPreparationAndRetryPreservePendingSpeech()
    {
        int loads = 0;
        await using var scanner = new BackgroundMapScanner(_ =>
            Interlocked.Increment(ref loads) == 1 ? throw new IOException("first load failed")
                : new Backend((_,_)=>Map("ready")),TestContext.Current.CancellationToken);
        await using var playback = new GuidancePlaybackManager(null,new NoPlayback(),()=>null);
        var guidance = new GuidanceCoordinator(playback:playback);
        var store = new GameSnapshotStore();
        using var navigation = new NavigationRuntime(guidance:guidance);
        var host = new NavigationHostSession(guidance,navigation,new(guidance,new()),store);
        var now = DateTimeOffset.UtcNow;
        var frame = store.Capture(now);
        host.Observe(frame,now,null,processJourney:false);
        guidance.Notify("status",frame.SessionId,new("queued","queued"));
        Assert.True(scanner.Prepare(Request(),now));
        await WaitFor(()=>scanner.AdoptReady().Error is not null);
        long scope = scanner.Retries.ScopeVersion;
        host.Observe(frame,now,scanner,processJourney:false);
        Assert.Equal("queued",Assert.Single(playback.Pending).Text);
        Assert.True(scanner.Prepare(Request(),DateTimeOffset.UtcNow.AddSeconds(6)));
        await WaitFor(()=>scanner.AdoptReady().IsPrepared);
        host.Observe(frame,now,scanner,processJourney:false);
        Assert.Equal(2,loads);
        Assert.Equal(scope,scanner.Retries.ScopeVersion);
        Assert.Equal("queued",Assert.Single(playback.Pending).Text);
        host.UnloadMap(scanner);
        Assert.Equal(scope+1,scanner.Retries.ScopeVersion);
        Assert.Empty(playback.Pending);
    }

    private sealed class NoPlayback : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file,CancellationToken token) => throw new InvalidOperationException("Audio is unavailable.");
    }

    [Fact]
    public async Task PreparationWithoutPositionCreatesBackendButDoesNotScanAndIsReused()
    {
        int created = 0, reads = 0;
        await using var scanner = new BackgroundMapScanner(_ =>
        {
            Interlocked.Increment(ref created);
            return new Backend((_, _) => { Interlocked.Increment(ref reads); return Map("ready"); });
        }, TestContext.Current.CancellationToken);
        Assert.True(scanner.Prepare(Request(), DateTimeOffset.UtcNow));
        await WaitFor(() => scanner.AdoptReady().Revision == 1);
        Assert.Equal(1, created);
        Assert.Equal(0, reads);
        Assert.Null(scanner.AdoptReady().Map);
        Assert.False(scanner.Prepare(Request(), DateTimeOffset.UtcNow));
        scanner.Request(Request(x: 100), DateTimeOffset.UtcNow);
        await WaitFor(() => scanner.AdoptReady().Map is not null);
        Assert.Equal(1, created);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task SlowRefreshKeepsReadyMapReadableAndWarningsRunning()
    {
        var first = Map("first");
        var second = Map("second");
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var scanner = new BackgroundMapScanner(_ => new Backend((_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return first;
            started.TrySetResult();
            release.Wait(token);
            return second;
        }), TestContext.Current.CancellationToken);
        scanner.Request(Request(), DateTimeOffset.UtcNow);
        await WaitFor(() => scanner.AdoptReady().Map is not null);
        scanner.Request(Request(x: 30), DateTimeOffset.UtcNow);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        try
        {
            // Capture must not wait for the refresh's I/O. Use a bounded task so a
            // regression holding the publication lock during Read fails without hanging.
            var snapshot = await Task.Run(scanner.Capture, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Same(first.Map, snapshot.Map?.Map);
            Assert.True(snapshot.IsScanning);
            var engine = new CameraWarningEngine();
            var now = DateTimeOffset.UtcNow;
            Assert.Single(engine.Update(new("session", "", false, true, now,
                [new("first", CameraApproach.UnavoidableAhead, 499, 499)]), now));
            Assert.Same(first.Map, scanner.AdoptReady().Map?.Map);
        }
        finally { release.Set(); }
        await WaitFor(() => ReferenceEquals(scanner.AdoptReady().Map?.Map, second.Map));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldSessionOrResourceCannotPublishAndArchivesAreNotDisposedDuringRead(bool resourceChange)
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = Map("current");
        int calls = 0, disposed = 0;
        await using var scanner = new BackgroundMapScanner(request => new Backend((_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult(); release.Wait(token); return Map("stale");
            }
            return current;
        }, () => Interlocked.Increment(ref disposed)), TestContext.Current.CancellationToken);
        scanner.Request(Request(), DateTimeOffset.UtcNow);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        try
        {
            scanner.Request(resourceChange ? Request(resource: "new") : Request(session: "new"), DateTimeOffset.UtcNow);
            Assert.Null(scanner.AdoptReady().Map);
            Assert.Equal(0, disposed);
            Assert.Equal(1, calls); // no parallel reads, including across resource changes
        }
        finally { release.Set(); }
        await WaitFor(() => scanner.AdoptReady().Map is not null);
        Assert.Same(current.Map, scanner.AdoptReady().Map?.Map);
        Assert.Equal(resourceChange ? 1 : 0, disposed);
        Assert.Equal(1, scanner.AdoptReady().Revision); // stale completion never published
    }

    [Fact]
    public async Task BusyWorkerCoalescesPositionsRatherThanBuildingAQueue()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new System.Collections.Concurrent.ConcurrentQueue<float>();
        await using var scanner = new BackgroundMapScanner(_ => new Backend((position, token) =>
        {
            seen.Enqueue(position.X);
            if (seen.Count == 1) { started.TrySetResult(); release.Wait(token); }
            return Map(position.X.ToString());
        }), TestContext.Current.CancellationToken);
        scanner.Request(Request(), DateTimeOffset.UtcNow);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        try
        {
            scanner.Request(Request(x: 30), DateTimeOffset.UtcNow);
            scanner.Request(Request(x: 60), DateTimeOffset.UtcNow);
            scanner.Request(Request(x: 90), DateTimeOffset.UtcNow);
        }
        finally { release.Set(); }
        await WaitFor(() => scanner.AdoptReady().Position.X == 90);
        Assert.Equal(new[] { 0f, 90f }, seen.ToArray());
    }

    [Fact]
    public async Task RefreshFailureRetainsSnapshotAndRetriesWithoutWaitingInCaller()
    {
        var ready = Map("ready");
        int calls = 0;
        await using var scanner = new BackgroundMapScanner(_ => new Backend((_, _) =>
            Interlocked.Increment(ref calls) == 2 ? throw new IOException("failed") : ready), TestContext.Current.CancellationToken);
        scanner.Request(Request(), DateTimeOffset.UtcNow);
        await WaitFor(() => scanner.AdoptReady().Map is not null);
        scanner.Request(Request(x: 30), DateTimeOffset.UtcNow);
        await WaitFor(() => scanner.AdoptReady().Error is not null);
        Assert.Same(ready.Map, scanner.AdoptReady().Map?.Map);
        Assert.False(scanner.Request(Request(x: 60), DateTimeOffset.UtcNow));
        Assert.True(scanner.Request(Request(x: 60), DateTimeOffset.UtcNow.AddSeconds(6)));
        await WaitFor(() => scanner.AdoptReady().Error is null);
        Assert.Same(ready.Map, scanner.AdoptReady().Map?.Map);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StationaryUpdatesDoNotDiscardACompletedRouteRefresh(bool movementQueued)
    {
        using var release=new ManualResetEventSlim();
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolved=Map("route-ready");
        int reads=0;
        var token=TestContext.Current.CancellationToken;
        await using var scanner=new BackgroundMapScanner(_=>new Backend((_,cancellation)=>
        {
            if(Interlocked.Increment(ref reads)!=1)return resolved;
            started.TrySetResult();
            release.Wait(cancellation);
            return Map("nearby");
        }),token);
        var request=Request();
        var now=DateTimeOffset.UtcNow;
        scanner.Request(request,now);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8),token);
        try
        {
            if(movementQueued)Assert.True(scanner.Request(Request(x:30),now));
            scanner.RefreshRoute(request.ResourceId,planVersion:0);
            Assert.False(scanner.Request(request,now));
        }
        finally { release.Set(); }
        await WaitFor(()=>ReferenceEquals(scanner.AdoptReady().Map?.Map,resolved.Map));
        Assert.Equal(request.Position,scanner.Capture().Position);
        Assert.Equal(2,reads);
    }

    [Fact]
    public async Task InvalidateDiscardsInFlightMapAndShutdownWaitsBeforeDisposingArchive()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool disposed = false;
        var scanner = new BackgroundMapScanner(_ => new Backend((_, _) =>
        {
            started.TrySetResult();
            // Intentionally ignore scanner cancellation, as an archive read may do.
            release.Wait(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
            return Map("stale");
        }, () => disposed = true), TestContext.Current.CancellationToken);
        scanner.Request(Request(), DateTimeOffset.UtcNow);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        scanner.Invalidate();
        var stopping = scanner.DisposeAsync().AsTask();
        try { Assert.False(stopping.IsCompleted); Assert.False(disposed); Assert.Null(scanner.AdoptReady().Map); }
        finally { release.Set(); await stopping.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken); }
        Assert.True(disposed);
        Assert.Null(scanner.AdoptReady().Map);
    }
}
