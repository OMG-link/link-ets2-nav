using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "RouteManeuverPlanning")]
[Trait("Interface", "ReplayNavigation")]
[Trait("Interface", "RuntimeSpeechPlayback")]
public sealed class RandomRouteOfficialTransportTests(ITestOutputHelper output)
{
    [Fact]
    public void OfficialFerryAndTrainConnectionsResumeTheirJourneys()
    {
        string? root = Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_GAME");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "Set LINK_ETS2_ROUTE_TEST_GAME to the ETS2 installation directory.");
        var token = TestContext.Current.CancellationToken;
        using var mount = new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(root!));
        using var data = GameDataManager.FromMountedArchives(mount, Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_SIGN_CACHE"));
        data.PrepareSignAssociations(token, Console.WriteLine);
        var sectors = data.GetFiles(data.MapPath[..^4]).Where(path => Path.GetExtension(path) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().ToArray();
        var transportSectors = TransportSectors(sectors);
        var scanner = new NearbyCameraScanner(data);
        var (map, estimator) = RandomRouteAudit.ReadMap(scanner, transportSectors, token);
        Assert.NotNull(map.Ferries);
        var sampler = new RandomRouteSampler(map, data, token);
        output.WriteLine($"ETS2 {GameDataManager.ReadGameVersion(root!)}; {transportSectors.Length}/{sectors.Length} sectors; {mount.ArchivePaths.Count} archives; {mount.ActiveModPaths.Count} mods.");
        var ferry = Assert.Single(map.Ferries.DirectedLinks, link => !link.Source.Train
            && link.Source.Id == "calais" && link.Target.Id == "dover");
        var train = Assert.Single(map.Ferries.DirectedLinks, link => link.Source.Train
            && link.Source.Id == "tunnel_c" && link.Target.Id == "tunnel_d");
        var shortFerry = Assert.Single(map.Ferries.DirectedLinks, link => !link.Source.Train
            && link.Source.Id == "priwall" && link.Target.Id == "travemunde_p");
        Assert.InRange(Vector3.Distance(shortFerry.Source.Position, shortFerry.Target.UnloadPosition), 188, 190);
        var results = new List<object>();
        foreach (var (source, target) in new[] { ferry, train, shortFerry })
        {
            IEnumerable<ulong> LandEndpoints(FerryPort station, bool arrive)
            {
                var interfaces = station.Interfaces.ToHashSet();
                foreach (var road in map.Map.MapItems.Values.OfType<Road>()
                    .Where(road => interfaces.Contains(road.Node.Uid) || interfaces.Contains(road.ForwardNode.Uid)))
                    foreach (var direction in RandomRouteSampler.RoadTraversals(data.GetRoadNavigation(road)!))
                        if (interfaces.Contains(arrive ? direction.To : direction.From))
                            yield return arrive ? direction.From : direction.To;
                foreach (var lane in map.PrefabPaths.SelectMany(path => path.LanePaths))
                    if (lane.PrefabUid != station.PrefabUid && interfaces.Contains(arrive ? lane.ExitNodeUid : lane.EntryNodeUid))
                        yield return arrive ? lane.EntryNodeUid : lane.ExitNodeUid;
            }

            RandomRoute? route = null;
            foreach (var start in LandEndpoints(source, true).Distinct().Order())
            {
                foreach (var end in LandEndpoints(target, false).Distinct().Order())
                {
                    route = sampler.Find(start, end, token);
                    if (route?.Steps.Any(step => step.Transport is {} leg && leg.Source.Id == source.Id && leg.Target.Id == target.Id) == true)
                        break;
                    route = null;
                }
                if (route is not null) break;
            }
            Assert.True(route is not null, $"No directed route from {source.Id} to {target.Id}.");
            var input = RandomRouteAudit.BuildInput(route!, results.Count + 1, results.Count + 1, false, false, map, map.Map.NormalScale, token);
            var crossing = Assert.Single(route!.Steps, step => step.Transport is not null).Transport!;
            output.WriteLine($"{source.Id} -> {target.Id}, entrance {crossing.EntranceUid:X16}, exit {crossing.ExitUid:X16}, "
                + $"entrance plane: {source.Entrances.GetValueOrDefault(crossing.EntranceUid)?.Position}, source areas: "
                + map.FreeNavigationAreas.Count(area => area.Id == source.PrefabUid.ToString("X16")));
            var played = new List<object>();
            var cues = new List<SpeechUtterance>();
            var arrivals = new List<object>();
            var last = RandomRouteAudit.Replay(input, map, estimator, map.Map.NormalScale, played, cues, arrivals, false,
                _ => { }, token).Last();
            void Reject(Func<RouteReplaySignal, RouteReplaySignal> change)
            {
                var wrong = input with
                {
                    Frames = input.Frames.Select(frame => frame.Signal is {} signal ? frame with { Signal = change(signal) } : frame).ToArray()
                };
                var error = Assert.Throws<InvalidDataException>(() => RandomRouteAudit.Replay(wrong, map, estimator, map.Map.NormalScale,
                    [], [], [], false, _ => { }, token).Last());
                Assert.Contains("arrival was not confirmed", error.Message);
            }
            Reject(signal => signal with { Kind = signal.Kind == TransportKind.Train ? TransportKind.Ferry : TransportKind.Train });
            Reject(signal => signal with { Source = signal.Target, Target = signal.Source });
            Assert.Single(arrivals);
            Assert.Equal(input.Nodes[^1].Uid, route!.Goal);
            Assert.Equal(input.Frames[^1], last.Frame);
            Assert.Equal(!source.Train, cues.Any(cue => cue.Text.Contains("\u7801\u5934", StringComparison.Ordinal)));
            Assert.Single(cues, cue => cue.Text.StartsWith("\u51c6\u5907\u51fa\u53d1", StringComparison.Ordinal));
            Assert.DoesNotContain(cues, cue => cue.Text.StartsWith("\u91cd\u65b0\u89c4\u5212", StringComparison.Ordinal));
            Assert.Contains(cues, cue => cue.Text.EndsWith("\u5bfc\u822a\u7ed3\u675f\u3002", StringComparison.Ordinal));
            output.WriteLine($"{source.Id} -> {target.Id}: {route.Start:X16} -> {route.Goal:X16}; {input.Frames.Length} frames.");
            results.Add(new { source.Id, target = target.Id, route = input.Key, arrivals, played });
        }
        if (Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_REPORT") is { Length: > 0 } report)
        {
            report = Path.GetFullPath(report);
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static SectorCoordinate[] TransportSectors(SectorCoordinate[] sectors)
    {
        // Native station locations in the pinned ETS2 1.62.3.3 fixture.
        Vector3[] stations = [new(-30888, 0, -5464), new(-32502, 0, -7178), new(-30794, 0, -3108), new(-36082, 0, -7001), new(3497, 0, -19532)];
        var transportSectors = stations.SelectMany(position => NearbyCameraScanner.SectorsNear(position, 2600)).ToHashSet();
        return sectors.Where(transportSectors.Contains).ToArray();
    }
}
