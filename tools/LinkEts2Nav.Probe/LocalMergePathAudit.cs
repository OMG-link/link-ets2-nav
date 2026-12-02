using System.Diagnostics;
using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class LocalMergePathAudit
{
    private const string Usage = "用法：audit-local-merge-paths <ETS2 安装目录> [game.log.txt]";

    internal static int Run(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        if (args.Length is < 1 or > 2)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            string root = Path.GetFullPath(args[0]);
            using var mount = args.Length == 2
                ? OfficialArchiveMount.FromGameLog(root, File.ReadLines(args[1]))
                : new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(root));
            using var data = GameDataManager.FromMountedArchives(mount);
            var sectors = data.GetFiles(data.MapPath[..^4]).Where(path => Path.GetExtension(path) == ".base")
                .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(sector => sector.X)
                .ThenBy(sector => sector.Z).ToArray();
            if (sectors.Length == 0) throw new NavigationContractException("No mounted map sectors were found.");

            var clock = Stopwatch.StartNew();
            var scanner = new NearbyCameraScanner(data);
            var snapshot = scanner.ReadNearby(Vector3.Zero, coverage: MapScanCoverage.FromRecordedSectors(Vector3.Zero, sectors));
            if (sectors.Except(snapshot.Map.Sectors.Keys).Any())
                throw new NavigationContractException("The mounted map contains unread sectors.");
            var graph = snapshot.NativeGraph ?? throw new NavigationContractException("The scanner did not build a native graph.");
            Console.WriteLine($"Auditing {sectors.Length} sectors from {GameDataManager.ReadGameVersion(root)}.");
            Verify(graph.Edges);
            Console.WriteLine(FormattableString.Invariant($"Full map audit completed in {clock.Elapsed.TotalSeconds:F3}s."));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("局部合流路径检查失败。");
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    internal static void Verify(IReadOnlyList<DirectedRoad> graph)
    {
        var owners = new Dictionary<(ulong Prefab, ulong Entry, ulong Exit), DirectedRoad>();
        var throughEdges = graph.Where(edge => !edge.ReturnsToEntry && edge.LanePaths.Count > 0).ToArray();
        foreach (var edge in throughEdges)
        {
            var key = Passage(edge.LanePaths[0]);
            if (key.Entry != edge.StartNodeUid || key.Exit != edge.EndNodeUid ||
                edge.LanePaths.Any(path => Passage(path) != key))
                throw new NavigationContractException($"Edge {edge.Id} contains a lane path from another prefab passage.");
            if (!owners.TryAdd(key, edge))
                throw new NavigationContractException($"Prefab passage {key.Prefab:X16}/{key.Entry:X16}/{key.Exit:X16} is split between {owners[key].Id} and {edge.Id}.");
        }

        // ToLookup keeps the order of the old non-return flattening within each passage.
        // Every candidate first path is checked, including paths that cannot form a merge.
        var legacy = throughEdges.SelectMany(edge => edge.LanePaths).ToLookup(Passage);
        int checkedPaths = 0;
        foreach (var edge in throughEdges)
        foreach (var first in edge.LanePaths)
        {
            var oldPaths = legacy[Passage(first)].Where(EligibleEntryLane);
            var newPaths = edge.LanePaths.Where(EligibleEntryLane);
            if (!oldPaths.SequenceEqual(newPaths, ReferenceEqualityComparer.Instance))
                throw new NavigationContractException($"Filtered paths or order differ on {edge.Id}, entry lane {first.EntryLane}.");
            checkedPaths++;

            bool EligibleEntryLane(PrefabLanePath path) => path.EntryLaneCount == first.EntryLaneCount &&
                path.EntryOrder >= 0 && path.EntryOrder < first.EntryLaneCount;
        }
        if (checkedPaths == 0) throw new NavigationContractException("The native graph has no through lane paths.");
        Console.WriteLine($"Local merge paths: {checkedPaths} first paths, {owners.Count} unique passage edges; filtered paths and order match.");
    }

    private static (ulong Prefab, ulong Entry, ulong Exit) Passage(PrefabLanePath path)
        => (path.PrefabUid, path.EntryNodeUid, path.ExitNodeUid);
}
