using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class JunctionLaneAudit
{
    public static int Run(string[] arguments, TextWriter output, TextWriter error)
    {
        if (arguments.Contains("--help"))
        {
            output.WriteLine("Usage: audit-junction-lanes --game-path <ETS2 directory> --output <report.json>");
            output.WriteLine("Scans the base map and all installed official DLC, with no mods. Exit codes: 0 pass, 1 scan failure, 2 usage error.");
            return 0;
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < arguments.Length; i += 2)
        {
            if (i + 1 == arguments.Length || arguments[i] is not ("--game-path" or "--output")
                || !options.TryAdd(arguments[i], arguments[i + 1]))
            {
                error.WriteLine("Invalid options. Run audit-junction-lanes --help.");
                return 2;
            }
        }
        if (!options.TryGetValue("--game-path", out string? root) || !options.TryGetValue("--output", out string? report))
        {
            error.WriteLine("Both --game-path and --output are required.");
            return 2;
        }
        try
        {
            return Scan(Path.GetFullPath(root), Path.GetFullPath(report), output);
        }
        catch (Exception exception)
        {
            error.WriteLine(exception);
            return 1;
        }
    }

    private static int Scan(string root, string report, TextWriter output)
    {
        string version = GameDataManager.ReadGameVersion(root)
            ?? throw new InvalidDataException("The game executable has no file version.");
        var archives = OfficialArchiveMount.FindInstalledArchives(root);
        using var mount = new OfficialArchiveMount(archives);
        using var data = new GameDataManager(mount.FileSystem) { MapVersion = version };
        var definitions = new SpeedLimitDefinitionReader(data);
        using var evidence = new SectorReadEvidence();
        var map = new AuditMap(evidence);
        var sectors = mount.FileSystem.GetFiles("/map/europe").Where(path => Path.GetExtension(path) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(sector => sector.X).ThenBy(sector => sector.Z).ToArray();
        if (sectors.Length == 0) throw new InvalidDataException("No official Europe map sectors were found.");
        map.Read("/map/europe.mbd", mount.FileSystem, sectors);
        evidence.End();
        var failures = evidence.Failures.Select(item => new Failure(null, null, null, null, $"{item.Key}: {item.Value}")).ToList();
        foreach (var sector in sectors.Except(map.Sectors.Keys))
            failures.Add(new(null, null, null, null, $"Missing sector {sector}"));

        var referenced = map.MapItems.Values.SelectMany(HostMapView.NodesOf).Select(node => node.Uid).ToHashSet();
        var nodes = map.Nodes.Where(pair => referenced.Contains(pair.Key)).ToDictionary();
        map.Nodes.Clear();
        IReadOnlyList<MapItem> Connected(ulong uid) => nodes.GetValueOrDefault(uid) is { } node
            ? new[] { node.BackwardItem, node.ForwardItem }.OfType<MapItem>().Select(item => map.MapItems.GetValueOrDefault(item.Uid))
                .OfType<MapItem>().DistinctBy(item => item.Uid).ToArray()
            : [];

        var prefabs = map.MapItems.Values.OfType<Prefab>().ToArray();
        var sources = new List<PrefabPermissionSource>(prefabs.Length);
        var resources = new Dictionary<ulong, string>();
        foreach (var prefab in prefabs)
        {
            string? resource = data.World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor;
            try
            {
                if (data.GetPrefabNavigationDescription(prefab, resource) is not { } descriptor)
                    throw new InvalidDataException("No navigation descriptor in the effective prefab definition.");
                resources.Add(prefab.Uid, resource!);
                sources.Add(new(prefab, descriptor));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NavigationContractException)
            {
                failures.Add(new($"{prefab.Uid:X16}", resource, null, null, exception.Message));
            }
        }
        output.WriteLine($"Read {map.Sectors.Count}/{sectors.Length} sectors and {sources.Count}/{prefabs.Length} prefab descriptors.");
        var permissions = PrefabPlayerAccessWindow.Build(sources, definitions.RoadLanePlayerAccess,
            definitions.RoadPlayerAccess, definitions.RulePlayerAccess, Connected);
        var ringIndex = new RoundaboutMapIndex();
        foreach (var source in sources)
            ringIndex.AddPrefab(source.Prefab, permissions[source.Prefab.Uid], resources[source.Prefab.Uid]);
        foreach (var road in map.MapItems.Values.OfType<Road>()) ringIndex.AddRoad(road, definitions);
        ringIndex.BuildNewSectors(sectors);
        var ringMembers = ringIndex.Structures.SelectMany(ring => ring.PrefabUids).ToHashSet();
        // A ring search also reaches loaded dead ends. Validate only the native
        // object dependencies, using the full-map inventory rather than a window.
        foreach (ulong boundary in ringIndex.UnresolvedBoundaryNodes.Values.SelectMany(nodes => nodes).Distinct())
        {
            if (!nodes.TryGetValue(boundary, out var node) || new[] { node.BackwardItem, node.ForwardItem }
                .OfType<MapItem>().Any(item => !map.MapItems.ContainsKey(item.Uid) && !map.Filtered.Contains(item.Uid)))
                failures.Add(new(null, null, $"{boundary:X16}", null, "Roundabout boundary references an unread map object."));
        }
        output.WriteLine($"Identified {ringIndex.Structures.Count} roundabouts with {ringMembers.Count} prefab members.");
        int junctions = 0;
        int junctionCombinations = 0;
        int ramps = 0;
        int rampCombinations = 0;
        int expectedJunctionCombinations = 0;
        int expectedRampCombinations = 0;
        int requiredSelections = 0;
        var samples = new Dictionary<string, object>(StringComparer.Ordinal);
        var boundaryCounts = new Dictionary<JunctionLaneBoundary, int>();
        var planning = new JunctionLanePlanning(data, map.MapItems.Values.OfType<TrafficArea>());
        foreach (var source in sources)
        {
            var prefab = source.Prefab;
            if (ringMembers.Contains(prefab.Uid)) continue;
            var descriptor = permissions[prefab.Uid].Descriptor;
            string resource = resources[prefab.Uid];
            var (junction, analyzer) = planning.Analyze(prefab, descriptor, resource);
            if (analyzer is null && !junction.IsAnyJunction) continue;
            var exits = Enumerable.Range(0, descriptor.Nodes.Count).ToDictionary(
                index => prefab.Nodes[index].Uid,
                index => descriptor.Nodes[(index + prefab.Origin) % descriptor.Nodes.Count].OutputLines.Where(curve => curve >= 0).ToArray());
            bool hasJunction = false;
            bool hasRamp = false;
            IReadOnlyList<DirectedRoad>? rampGeometry = null;
            for (int index = 0; index < prefab.Nodes.Count; index++)
            {
                ulong entry = prefab.Nodes[index].Uid;
                var control = PrefabLaneTopology.ControlOf(prefab, descriptor, entry)!;
                var reachable = PrefabLaneTopology.ReachableCurves(descriptor, control.InputLines.Where(curve => curve >= 0));
                var targets = exits.Where(pair => pair.Value.Any(reachable.Contains)).Select(pair => pair.Key).ToArray();
                if (targets.Length == 0) continue;
                JunctionLaneLayout? layout;
                try
                {
                    layout = analyzer?.ForApproach(index);
                }
                catch (NavigationContractException exception)
                {
                    foreach (ulong exit in targets)
                        failures.Add(new($"{prefab.Uid:X16}", resource, $"{entry:X16}", $"{exit:X16}", exception.Message));
                    expectedJunctionCombinations += targets.Length;
                    continue;
                }
                if (layout is not null)
                {
                    hasJunction = true;
                    expectedJunctionCombinations += targets.Length;
                    boundaryCounts[layout.Boundary] = boundaryCounts.GetValueOrDefault(layout.Boundary) + 1;
                    if (!layout.Lanes.SelectMany(lane => lane.Exits).ToHashSet().SetEquals(targets))
                    {
                        failures.Add(new($"{prefab.Uid:X16}", resource, $"{entry:X16}", null, "Layout and native graph disagree about reachable exits."));
                        continue;
                    }
                    foreach (ulong exit in targets)
                    {
                        junctionCombinations++;
                        var instruction = layout.Instruction(exit);
                        if (instruction is null) continue;
                        requiredSelections++;
                        int entranceCount = control.InputLines.Count(curve => curve >= 0);
                        int[] selected = Enumerable.Range(0, layout.Lanes.Count).Where(lane => layout.Lanes[lane].Exits.Contains(exit)).ToArray();
                        string label = $"{layout.Boundary}/{(entranceCount == 1 ? "single-in" : "multi-in")}";
                        if (selected[^1] - selected[0] + 1 != selected.Length) label += "/nonconsecutive";
                        samples.TryAdd(label, new
                        {
                            Prefab = $"{prefab.Uid:X16}", Resource = resource, Entry = $"{entry:X16}", Exit = $"{exit:X16}",
                            EntranceLanes = entranceCount, X = prefab.Nodes[index].Position.X, Z = prefab.Nodes[index].Position.Z,
                            Instruction = instruction, Lanes = layout.Lanes.Select(lane => new
                            {
                                lane.Curve, lane.Lateral, lane.Position.X, lane.Position.Y, lane.Position.Z,
                                Exits = lane.Exits.Select(uid => $"{uid:X16}")
                            })
                        });
                    }
                }
                else if ((junction with { CrossingCount = 0 }).IsRampPassage(targets.Count(target => target != entry)))
                {
                    hasRamp = true;
                    expectedRampCombinations += targets.Count(target => target != entry);
                    rampGeometry ??= PrefabPathGeometry.Build(prefab, descriptor);
                    foreach (ulong exit in targets.Where(target => target != entry))
                    {
                        var passage = rampGeometry.SingleOrDefault(path => path.StartNodeUid == entry && path.EndNodeUid == exit);
                        var branch = passage?.ForkInfo?.Branches.SingleOrDefault(branch => branch.ExitNode == exit);
                        if (branch is null || !branch.EntryLanes.ToHashSet().SetEquals(passage!.LanePaths.Select(path => path.EntryLane)))
                        {
                            failures.Add(new($"{prefab.Uid:X16}", resource, $"{entry:X16}", $"{exit:X16}",
                                "Native ramp inheritance did not cover the reachable branch."));
                            continue;
                        }
                        rampCombinations++;
                    }
                }
            }
            if (hasJunction) junctions++;
            if (hasRamp) ramps++;
        }
        var result = new
        {
            GameVersion = version, Archives = archives.Select(Path.GetFileName), ExpectedSectors = sectors.Length,
            ReadSectors = map.Sectors.Count, PlacedPrefabs = prefabs.Length, ReadDescriptors = sources.Count,
            Roundabouts = ringIndex.Structures.Count, RoundaboutPrefabs = ringMembers.Count,
            JunctionInstances = junctions, ExpectedJunctionCombinations = expectedJunctionCombinations,
            JunctionCombinations = junctionCombinations, RequiredSelections = requiredSelections, BoundaryCounts = boundaryCounts,
            RampInstances = ramps, ExpectedRampCombinations = expectedRampCombinations, RampCombinations = rampCombinations,
            Samples = samples, Failures = failures
        };
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        output.WriteLine($"{junctions} junctions ({junctionCombinations} approaches/exits), {ramps} ramps ({rampCombinations} approaches/exits), {failures.Count} failures.");
        return failures.Count == 0 ? 0 : 1;
    }

    private sealed record Failure(string? PrefabUid, string? Resource, string? Approach, string? Exit, string Reason);

    private sealed class AuditMap(SectorReadEvidence evidence) : TruckLib.ScsMap.Map
    {
        public HashSet<ulong> Filtered { get; } = [];

        protected override void OnSectorLoading(Sector sector, int index, int total) => evidence.Begin(sector.Coordinate);

        protected override bool PostProcessItem(MapItem item)
        {
            if (item is Road road)
            {
                road.Left.Terrain = null;
                road.Right.Terrain = null;
                return true;
            }
            if (item is Prefab prefab)
            {
                foreach (var node in prefab.PrefabNodes) node.Terrain = null;
                return true;
            }
            if (item is TrafficArea { RemoveSemaphores: true }) return true;
            Filtered.Add(item.Uid);
            return false;
        }
    }
}
