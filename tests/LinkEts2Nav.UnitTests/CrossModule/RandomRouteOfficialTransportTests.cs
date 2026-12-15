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
    public void OfficialFerryAndTrainConnectionsResumeTheirJourneys() => RunOfficialTransport();

    [Fact]
    public void PrepareOfficialTransportComparisonCache()
    {
        string? cache = Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_CACHE");
        Assert.SkipWhen(string.IsNullOrEmpty(cache), "Set LINK_ETS2_ROUTE_TEST_CACHE to write fixed comparison inputs.");
        RunOfficialTransport(cache);
    }

    private void RunOfficialTransport(string? cachePath = null)
    {
        string? root = Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_GAME");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "Set LINK_ETS2_ROUTE_TEST_GAME to the ETS2 installation directory.");
        var token = TestContext.Current.CancellationToken;
        using var mount = new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(root!));
        using var data = GameDataManager.FromMountedArchives(mount, Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_SIGN_CACHE"));
        data.PrepareAssociationIndexes(token, Console.WriteLine);
        var sectors = data.GetFiles(data.MapPath[..^4]).Where(path => Path.GetExtension(path) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().ToArray();
        var transportSectors = TransportSectors(sectors);
        var scanner = new MapWindowScanner(data);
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
        var ancona = Assert.Single(map.Ferries.DirectedLinks, link => !link.Source.Train
            && link.Source.Id == "ancona" && link.Target.Id == "split");
        Assert.InRange(Vector3.Distance(shortFerry.Source.Position, shortFerry.Target.UnloadPosition), 188, 190);
        var results = new List<object>();
        var fixedInputs = new List<RandomRouteInput>();
        foreach (var (source, target) in new[] { ferry, train, shortFerry, ancona })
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
            var starts=source.Id=="ancona"?[0x4D31C328A5C50000UL]:LandEndpoints(source,true).Distinct().Order().ToArray();
            foreach (var start in starts)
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
            var input = RandomRouteAudit.BuildInput(route!, fixedInputs.Count + 1, fixedInputs.Count + 1, false, false, map, map.Map.NormalScale, token);
            fixedInputs.Add(input);
            if (cachePath is not null) continue;
            var crossing = Assert.Single(route!.Steps, step => step.Transport is not null).Transport!;
            if(source.Id=="ancona")Assert.Equal(0x4D31C18855450000UL,crossing.EntranceUid);
            output.WriteLine($"{source.Id} -> {target.Id}, entrance {crossing.EntranceUid:X16}, exit {crossing.ExitUid:X16}.");
            var played = new List<object>();
            var cues = new List<SpeechUtterance>();
            var arrivals = new List<object>();
            var replay = RandomRouteAudit.Replay(input, map, estimator, map.Map.NormalScale, played, cues, arrivals, false,
                _ => { }, token).ToArray();
            var last=replay[^1];
            var stationArrivals = new List<object>();
            var stationCues = new List<SpeechUtterance>();
            var stationStart = RandomRouteAudit.FromFirstStation(input);
            var stationEnd = RandomRouteAudit.Replay(stationStart,map,estimator,map.Map.NormalScale,[],stationCues,
                stationArrivals,false,_=>{},token).Last();
            Assert.Equal(input.Frames[^1],stationEnd.Frame);
            Assert.Equal(arrivals,stationArrivals);
            Assert.Contains(stationCues,cue=>cue.Text.EndsWith("导航结束。",StringComparison.Ordinal));
            var offsite = stationStart with
            { Frames = stationStart.Frames.Select(frame => frame.Arrival ? frame with { X = frame.X + 1000 } : frame).ToArray() };
            Assert.Contains("arrival was not confirmed",Assert.Throws<InvalidDataException>(() =>
                RandomRouteAudit.Replay(offsite,map,estimator,map.Map.NormalScale,[],[],[],false,_=>{},token).Last()).Message);
            Assert.Single(arrivals);
            Assert.Equal(input.Nodes[^1].Uid, route!.Goal);
            Assert.Equal(input.Frames[^1], last.Frame);
            Assert.True(!source.Train==cues.Any(cue=>cue.Text.Contains("\u7801\u5934",StringComparison.Ordinal)),
                string.Join(Environment.NewLine,replay.Where(item=>item.Frame.Visit<=2)
                    .Select(item=>$"{item.Frame.Visit}/{item.Frame.Fraction}: {item.Navigation.State} " +
                        string.Join(" ",item.Navigation.Upcoming.Select(action=>$"{action.Kind}@{action.DistanceMeters:R}")))));
            Assert.Single(cues, cue => cue.Text.StartsWith("\u51c6\u5907\u51fa\u53d1", StringComparison.Ordinal));
            Assert.DoesNotContain(cues, cue => cue.Text.StartsWith("\u91cd\u65b0\u89c4\u5212", StringComparison.Ordinal));
            Assert.Contains(cues, cue => cue.Text.EndsWith("\u5bfc\u822a\u7ed3\u675f\u3002", StringComparison.Ordinal));
            output.WriteLine($"{source.Id} -> {target.Id}: {route.Start:X16} -> {route.Goal:X16}; {input.Frames.Length} frames.");
            results.Add(new { source.Id, target = target.Id, route = input.Key, arrivals, stationArrivals, played });
        }
        if (cachePath is not null)
        {
            using var identified = GameDataManager.FromMountedArchives(mount, gamePath: root);
            RandomRouteCache.Write(cachePath, identified.GetStrictIdentity(token), 0, fixedInputs.ToArray(), token);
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
        Vector3[] stations = [new(-30888, 0, -5464), new(-32502, 0, -7178), new(-30794, 0, -3108), new(-36082, 0, -7001),
            new(3497, 0, -19532), new(11085, 0, 39348), new(21758, 0, 41206)];
        var transportSectors = stations.SelectMany(position => MapWindowScanner.SectorsNear(position, 2600)).ToHashSet();
        return sectors.Where(transportSectors.Contains).ToArray();
    }
}
