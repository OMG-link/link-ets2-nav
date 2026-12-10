using ETS2LA.Backend.Events;
using ETS2LA.Game;
using ETS2LA.Game.SDK;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "MapData")]
public sealed class OfficialArchiveMountTests
{
    [Fact]
    public void ResolverUsesMountedOfficialArchivesAndLastMountPriority()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "LinkNavGame"));
        string basePath = Path.Combine(root, "base.scs");
        string dlcPath = Path.Combine(root, "dlc_east.scs");
        var plan = OfficialArchiveMount.ResolveGameLog(root,
        [
            "[hashfs] dlc_balt.scs: Created and validated, 42 entries",
            $"[fs] device {basePath} mounted to scs pool.",
            $"[fs] device {dlcPath} mounted to scs pool.",
            $"[fs] device {Path.Combine(root, "unofficial.scs")} mounted to scs pool."
        ]);
        Assert.Equal(new[] { dlcPath, basePath }, plan.ArchivePaths);
        Assert.False(plan.HasMods);
    }

    [Fact]
    public void ResolverRemovesUnmountedArchivesAndTracksMods()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "LinkNavGame"));
        string mod = Path.Combine(Path.GetTempPath(), "economy.zip");
        var plan = OfficialArchiveMount.ResolveGameLog(root,
        [
            $"[fs] device {Path.Combine(root, "base.scs")} mounted to scs pool.",
            $"[fs] device {mod} mounted to mod pool.",
            "[hashfs] base.scs: Unmounted."
        ]);
        Assert.Empty(plan.ArchivePaths);
        Assert.True(plan.HasMods);
        Assert.Equal(mod, Assert.Single(plan.ModPaths));
    }

    [Fact]
    public async Task NavigationWaitsWhenGameUnloadsItsArchivesBeforeTheHostClearsTheInstallation()
    {
        string root = Directory.CreateTempSubdirectory("nav-game-exit-").FullName;
        string log = Path.Combine(root, "game.log.txt");
        await File.WriteAllLinesAsync(log,
        [
            $"[fs] device {Path.Combine(root, "base.scs")} mounted to scs pool.",
            "[hashfs] base.scs: Unmounted."
        ], TestContext.Current.CancellationToken);
        var game = new Installation
        {
            Type = GameType.EuroTruckSimulator2, Path = root, DocumentsPath = root,
            ExecutablePath = Path.Combine(root, "eurotrucks2.exe"), IsParsed = true
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var observations = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ticks = 0;
        Task run = NavPlugin.RunStandaloneAsync(() =>
        {
            if (++ticks == 3) observations.SetResult();
            return game;
        }, stop.Token);
        try
        {
            var completed = await Task.WhenAny(run, observations.Task).WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
            if (completed == run) await run;
            Assert.Same(observations.Task, completed);
        }
        finally
        {
            stop.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { File.Delete(log); Directory.Delete(root); }
        }
    }

    [Fact]
    public void WinterDlcIsIncludedWhenMountedAndUnmountedModsAreRemoved()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "LinkNavGame"));
        string winter = Path.Combine(root, "dlc_winter.scs");
        string mod = Path.Combine(Path.GetTempPath(), "old_mod.zip");
        var plan = OfficialArchiveMount.ResolveGameLog(root,
        [
            $"[fs] device {winter} mounted to scs pool.",
            $"[fs] device {mod} mounted to mod pool.",
            $"[zipfs] {mod}: Unmounted."
        ]);
        Assert.Equal(winter, Assert.Single(plan.ArchivePaths));
        Assert.False(plan.HasMods);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneClearsThePreviousSdkRouteWhenItsMapChanges(bool unload)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        string root = Directory.CreateTempSubdirectory("nav-map-change-").FullName;
        string first = Path.Combine(root, "first");
        string second = Path.Combine(root, "second");
        Installation Game(string path, bool unmounted)
        {
            Directory.CreateDirectory(path);
            string mount = $"[fs] device {Path.Combine(path, "base.scs")} mounted to scs pool.";
            File.WriteAllLines(Path.Combine(path, "game.log.txt"), unmounted ? [mount, "[hashfs] base.scs: Unmounted."] : [mount]);
            return new()
            {
                Type = GameType.EuroTruckSimulator2, Path = path, DocumentsPath = path,
                ExecutablePath = Path.Combine(path, "eurotrucks2.exe"), IsParsed = true
            };
        }
        var original = Game(first, false);
        var changed = Game(second, unload);
        var observed = new TaskCompletionSource<(string Before, NavDiagnosticSnapshot After)>(TaskCreationOptions.RunContinuationsAsynchronously);
        string before = "";
        int ticks = 0;
        Task run = NavPlugin.RunStandaloneAsync(() =>
        {
            switch (++ticks)
            {
                case 2:
                    Events.Current.Publish(Ets2LaGameDataSource.NavigationTopic, new NavigationData
                    {
                        entries = [new() { nodeUid = 1, distanceToEnd = 500, timeToEnd = 50 }, new() { nodeUid = 2 }]
                    });
                    break;
                case 4:
                    before = NavDiagnostics.Current.RouteState;
                    break;
                case 5:
                    observed.SetResult((before, NavDiagnostics.Current));
                    break;
            }
            return ticks < 4 ? original : changed;
        }, stop.Token);
        try
        {
            var completed = await Task.WhenAny(run, observed.Task).WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
            if (completed == run) await run;
            var (oldRoute, diagnostic) = await observed.Task;
            Assert.Equal("Available", oldRoute);
            Assert.Equal("Unknown", diagnostic.RouteState);
            if (unload) Assert.Contains("等待 ETS2 加载地图资源", diagnostic.State);
        }
        finally
        {
            stop.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally
            {
                File.Delete(Path.Combine(first, "game.log.txt"));
                File.Delete(Path.Combine(second, "game.log.txt"));
                Directory.Delete(first);
                Directory.Delete(second);
                Directory.Delete(root);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangedArchiveLogResetsTheRouteWithTheSameInstallation(bool standalone)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var directory = Directory.CreateTempSubdirectory("nav-live-mount-");
        string root = directory.FullName;
        string log = Path.Combine(root, "game.log.txt");
        string first = $"[fs] device {Path.Combine(root, "base.scs")} mounted to scs pool.";
        string replacement = $"[fs] device {Path.Combine(root, "dlc_east.scs")} mounted to scs pool.";
        File.WriteAllLines(log, [first]);
        var game = new Installation
        {
            Type = GameType.EuroTruckSimulator2, Path = root, DocumentsPath = root,
            ExecutablePath = Path.Combine(root, "eurotrucks2.exe"), IsParsed = true
        };
        // Model the ETS2LA map publication without starting the host parser.
        var mapField = typeof(Installation).GetField("map",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        void PublishHostMap() => mapField.SetValue(game, new ETS2LA.Game.Data.MapData());
        if (!standalone) PublishHostMap();

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ticks = 0;
        var elapsed = new System.Diagnostics.Stopwatch();
        int hostReplacementTick = 0;
        bool hadRoute = false;
        bool remounted = false;
        void PublishRoute() => Events.Current.Publish(Ets2LaGameDataSource.NavigationTopic, new NavigationData
        {
            entries = [new() { nodeUid = 1, distanceToEnd = 500, timeToEnd = 50 }, new() { nodeUid = 2 }]
        });

        Installation Current()
        {
            ticks++;
            if (ticks == 1) elapsed.Start();
            if (ticks == 2) PublishRoute();
            if (ticks == 4)
            {
                hadRoute = NavDiagnostics.Current.RouteState == "Available";
                File.WriteAllLines(log, [first, "[hashfs] base.scs: Unmounted.", replacement]);
            }

            if (!remounted && elapsed.Elapsed >= TimeSpan.FromSeconds(4.5)
                && NavDiagnostics.Current.RouteState == "Unknown")
            {
                remounted = true;
                if (standalone) completed.TrySetResult();
                else PublishRoute();
            }
            else if (remounted && !standalone)
            {
                if (hostReplacementTick == 0 && NavDiagnostics.Current.RouteState == "Available")
                {
                    hostReplacementTick = ticks;
                    PublishHostMap();
                }
                else if (hostReplacementTick > 0 && ticks == hostReplacementTick + 1)
                {
                    if (NavDiagnostics.Current.RouteState == "Unknown") completed.TrySetResult();
                    else completed.TrySetException(new InvalidDataException("The replacement host map did not reset the route immediately."));
                }
            }
            if (!remounted && ticks % 5 == 0 && elapsed.Elapsed < TimeSpan.FromSeconds(4.5))
                PublishRoute();
            return game;
        }

        Task run = standalone ? NavPlugin.RunStandaloneAsync(Current, stop.Token)
            : NavPlugin.RunAsync(Current, standalone: false, stop.Token);
        try
        {
            Task finished = await Task.WhenAny(run, completed.Task).WaitAsync(TimeSpan.FromSeconds(12), stop.Token);
            await finished;
            Assert.Same(completed.Task, finished);
            Assert.True(hadRoute);
        }
        finally
        {
            stop.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Theory]
    [InlineData("map/europe/sec+0000+0000.base", true)]
    [InlineData("model/speedcamera/camera.pmg", true)]
    [InlineData("prefab/road.ppd", true)]
    [InlineData("unit/hookup/speed_camera.sii", true)]
    [InlineData("def/world/model.sii", true)]
    [InlineData("def/economy_data.sii", false)]
    [InlineData("def/traffic_data.sii", false)]
    [InlineData("manifest.sii", false)]
    public void OnlyMapRelevantOverridesBlockOfficialMapMode(string path, bool expected)
        => Assert.Equal(expected, OfficialArchiveMount.IsRelevantAsset(path));
}
