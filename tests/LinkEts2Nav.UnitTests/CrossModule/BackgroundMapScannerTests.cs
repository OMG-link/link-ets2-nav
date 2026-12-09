using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed partial class BackgroundMapScannerTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RuntimeSpeechPlayback")]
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

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "MapPublicationRouteQuery")]
    [Trait("Interface", "RouteTrafficRules")]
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
}
