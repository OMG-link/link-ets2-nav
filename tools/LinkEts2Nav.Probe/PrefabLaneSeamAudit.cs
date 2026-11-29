using System.Diagnostics;
using System.Text.Json;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class PrefabLaneSeamAudit
{
    internal static int Run(string[] arguments)
    {
        if (arguments.Length is < 2 or > 3)
        {
            Console.Error.WriteLine("Usage: audit-prefab-lane-seams <ETS2 directory> <report.json> [game.log.txt]");
            return 2;
        }

        string root = Path.GetFullPath(arguments[0]);
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(root, "bin", "win_x64", "eurotrucks2.exe"));
        var archives = arguments.Length == 3 ? TrafficSignalAudit.MountedArchives(root, arguments[2], version)
            : OfficialArchiveMount.FindInstalledArchives(root);
        using var mount = new OfficialArchiveMount(archives);
        using var data = new GameDataManager(mount.FileSystem);
        using var evidence = new SectorReadEvidence();
        var map = new AuditMap(evidence);
        var sectors = mount.FileSystem.GetFiles("/map/europe").Where(path => Path.GetExtension(path) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(s => s.X).ThenBy(s => s.Z).ToArray();
        if (sectors.Length == 0) throw new InvalidDataException("The Europe map has no base sectors.");
        map.Read("/map/europe.mbd", mount.FileSystem, sectors);
        evidence.End();

        var failures = evidence.Failures.Select(pair => $"Sector {pair.Key}: {pair.Value}")
            .Concat(sectors.Except(map.Sectors.Keys).Select(sector => $"Unread sector {sector}")).ToList();
        string Resource(Prefab prefab) => data.World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor
            ?? throw new InvalidDataException($"Prefab {prefab.Uid:X16}, {prefab.Model}: missing PPD definition.");
        var nodes = map.MapItems.Values.OfType<Prefab>().SelectMany(p => p.Nodes).Select(n => n.Uid).Distinct().ToArray();
        var minimum = double.PositiveInfinity;
        Spacing? nearest = null;
        var violations = new List<Spacing>();
        var pending = new List<Dependency>();
        var index = new NativeLaneSeamIndex(map, prefab => data.GetPrefabDescription(Resource(prefab)));
        int seams = 0, sharedInterfaces = 0, spacingPairs = 0, matched = 0, emptyDirections = 0, unevenDirections = 0, partialDirections = 0;
        foreach (ulong uid in nodes)
        {
            if (!map.Nodes.TryGetValue(uid, out var raw) || raw is not Node node)
            {
                if (index.Get(uid).Issue is MissingMapObjects missing)
                    pending.Add(Dependency.At(uid, missing));
                else failures.Add($"Unclassified missing prefab interface {uid:X16}.");
                continue;
            }
            var (firstId, secondId) = NativeNodeConnections.DistinctReferences(node);
            if (firstId is not ulong a || secondId is not ulong b) continue;
            var first = map.MapItems.GetValueOrDefault(a) as Prefab;
            var second = map.MapItems.GetValueOrDefault(b) as Prefab;
            bool missingNeighbour = (first is null && !map.OtherItems.Contains(a)) || (second is null && !map.OtherItems.Contains(b));
            if (first is not null && second is not null) seams++;
            try
            {
                var one = ReadSide(first);
                var two = ReadSide(second);
                NativeLaneSide? ReadSide(Prefab? prefab)
                {
                    if (prefab is null) return null;
                    sharedInterfaces++;
                    string resource = Resource(prefab);
                    var side = NativeLaneSeamIndex.Ports(prefab, data.GetPrefabDescription(resource), uid);
                    CountSpacing(side, side.Inputs, resource, "input");
                    CountSpacing(side, side.Outputs, resource, "output");
                    return side;
                }
                if (missingNeighbour)
                {
                    if (index.Get(uid).Issue is MissingMapObjects missing) pending.Add(Dependency.At(uid, missing));
                    else failures.Add($"Unclassified unread neighbour at node {uid:X16}: {a:X16}, {b:X16}.");
                }
                if (one is null || two is null) continue;
                var resolved = index.Get(uid);
                if (resolved.Issue is MissingMapObjects incomplete)
                {
                    pending.Add(Dependency.At(uid, incomplete));
                    continue;
                }
                var result = resolved.Value ?? throw new InvalidDataException("The two placed prefabs have no seam result.");
                matched += result.Pairs.Count;
                foreach (var (from, to) in new[] { (one,two), (two,one) })
                {
                    int count = result.Pairs.Count(pair => pair.From == from.Prefab);
                    if (count == 0) emptyDirections++;
                    if (from.Outputs.Count != to.Inputs.Count) unevenDirections++;
                    if (count != 0 && (count != from.Outputs.Count || count != to.Inputs.Count)) partialDirections++;
                }

                void CountSpacing(NativeLaneSide side, IReadOnlyList<PrefabSeamPort> ports, string resource, string direction)
                {
                    for (int i = 0; i < ports.Count; i++)
                    for (int j = i + 1; j < ports.Count; j++)
                    {
                        spacingPairs++;
                        double gap = Math.Sqrt(NativeLaneSeamIndex.GapSquared(ports[i].Position, ports[j].Position));
                        var row = new Spacing(uid.ToString("X16"), side.Prefab.ToString("X16"), resource, direction, ports[i], ports[j], gap);
                        if (gap < minimum) { minimum = gap; nearest = row; }
                        if (gap <= NativeLaneSeamIndex.MinimumSpacingMeters) violations.Add(row);
                    }
                }
            }
            catch (Exception exception) { failures.Add($"Node {uid:X16}, prefab {a:X16}/{b:X16}: {exception}"); }
        }

        var summary = new { Sectors = sectors.Length, Prefabs = map.MapItems.Values.OfType<Prefab>().Count(), Seams = seams, SharedInterfaces = sharedInterfaces,
            Directions = seams * 2, Matched = matched, EmptyDirections = emptyDirections, UnevenDirections = unevenDirections,
            PartialDirections = partialDirections, SpacingPairs = spacingPairs, Minimum = nearest?.Gap, Violations = violations.Count,
            PendingDependencies = pending.Count, Failures = failures.Count };
        var report = new { Version = version.FileVersion, Archives = archives.Select(Path.GetFileName),
            Summary = summary, Nearest = nearest, Violations = violations, PendingDependencies = pending, Failures = failures };
        string path = Path.GetFullPath(arguments[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { IncludeFields = true, WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return failures.Count == 0 && violations.Count == 0 && spacingPairs > 0 ? 0 : 1;
    }

    private sealed record Spacing(string Node, string Prefab, string Resource, string Direction,
        PrefabSeamPort First, PrefabSeamPort Second, double Gap);
    private sealed record Dependency(string Node, string[] Missing)
    {
        internal static Dependency At(ulong node, MissingMapObjects issue)
            => new(node.ToString("X16"), issue.Keys.Select(key => $"{key.Kind}:{key.Uid:X16}").ToArray());
    }

    private sealed class AuditMap(SectorReadEvidence evidence) : TruckLib.ScsMap.Map
    {
        internal HashSet<ulong> OtherItems { get; } = [];
        protected override void OnSectorLoading(Sector sector, int index, int total) => evidence.Begin(sector.Coordinate);

        protected override bool PostProcessItem(MapItem item)
        {
            if (item is Prefab prefab)
            {
                foreach (var node in prefab.PrefabNodes) node.Terrain = null;
                return true;
            }
            OtherItems.Add(item.Uid);
            return false;
        }
    }
}
