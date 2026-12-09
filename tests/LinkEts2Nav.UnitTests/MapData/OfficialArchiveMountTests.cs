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
