using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class JunctionV3Audit
{
    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["--help"])
        {
            output.WriteLine("audit-junction-lanes --game-path <ETS2 directory> --output <report.json>");
            output.WriteLine("Offline V3 junction contract audit. Exit codes: 0 pass, 1 contract/read failure, 2 invalid arguments.");
            return 0;
        }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
            if (i + 1 >= args.Length || args[i] is not ("--game-path" or "--output") || !options.TryAdd(args[i], args[i + 1]))
            { error.WriteLine("Run audit-junction-lanes --help."); return 2; }
        if (!options.TryGetValue("--game-path", out string? game) || !options.TryGetValue("--output", out string? path))
        { error.WriteLine("Both --game-path and --output are required."); return 2; }
        try { return Scan(Path.GetFullPath(game), Path.GetFullPath(path), output); }
        catch (Exception exception) { error.WriteLine(exception); return 1; }
    }

    private sealed record Row(string Prefab, string Resource, string Entry, string[] NativeOutlets, string Classification,
        JunctionV3Evidence[] Sections, string? Contract, string? Failure)
    {
        public bool LanePerformanceExempt { get; init; }
        public JunctionV3Diagnostic[]? LanePerformanceDiagnostics { get; init; }
        public OutletResult[]? OutletResults { get; init; }
    }
    private sealed record OutletResult(string Outlet, string Outcome, SectionSelection[] Selections);
    private sealed record SectionSelection(JunctionNativeInterface Entry, JunctionV3Section Section,
        int LaneCount, int[] AvailableLanes, string? Instruction);
    private sealed record ReadFailure(string Prefab, string? Resource, string Reason);

    private static int Scan(string root, string report, TextWriter output)
    {
        string version = GameDataManager.ReadGameVersion(root) ?? throw new InvalidDataException("Missing game version.");
        var archives = OfficialArchiveMount.FindInstalledArchives(root);
        using var mount = new OfficialArchiveMount(archives);
        using var data = new GameDataManager(mount.FileSystem) { GameBuild = version };
        using var evidence = new SectorReadEvidence();
        var map = new JunctionLaneAudit.AuditMap(evidence);
        var sectors = mount.FileSystem.GetFiles("/map/europe").Where(file => Path.GetExtension(file) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(sector => sector.X).ThenBy(sector => sector.Z).ToArray();
        if (sectors.Length == 0) throw new InvalidDataException("No Europe map sectors.");
        map.Read("/map/europe.mbd", mount.FileSystem, sectors);
        evidence.End();
        var definitions = new TrafficRuleDefinitionReader(data);
        var sources = new List<PrefabPermissionSource>();
        var resource = new Dictionary<ulong, string>();
        var readFailures = new List<ReadFailure>();
        var prefabs = map.MapItems.Values.OfType<Prefab>().ToArray();
        foreach (var prefab in prefabs)
        {
            string? model = data.World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor;
            try
            {
                if (data.GetPrefabNavigationDescription(prefab, model) is not { } descriptor)
                    throw new InvalidDataException("No native descriptor in the installed archives.");
                sources.Add(new(prefab, descriptor)); resource.Add(prefab.Uid, model!);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NavigationContractException)
            { readFailures.Add(new(Hex(prefab.Uid), model, exception.Message)); }
        }
        output.WriteLine($"Read {map.Sectors.Count}/{sectors.Length} sectors and {sources.Count}/{prefabs.Length} placed prefab descriptors.");
        IReadOnlyList<MapItem> Connected(ulong node)
            => map.Nodes.TryGetValue(node, out var raw) && raw is Node value
                ? new[] { value.BackwardItem, value.ForwardItem }.OfType<MapItem>()
                    .Select(item => map.MapItems.GetValueOrDefault(item.Uid) ?? item).DistinctBy(item => item.Uid).ToArray() : [];
        var rawByUid = sources.ToDictionary(source => source.Prefab.Uid, source => source.Descriptor);
        var seams = new NativeLaneSeamIndex(map, prefab => rawByUid[prefab.Uid]);
        var permissions = PrefabPlayerAccessWindow.Build(sources, definitions.RoadLanePlayerAccess,
            definitions.RoadPlayerAccess, definitions.RulePlayerAccess, Connected, seams: seams);
        var index = new RoundaboutMapIndex();
        foreach (var source in sources) index.AddPrefab(source.Prefab, permissions[source.Prefab.Uid], resource[source.Prefab.Uid]);
        foreach (var road in map.MapItems.Values.OfType<Road>()) index.AddRoad(road, definitions);
        index.BuildNewSectors(sectors, default, null, seams);
        foreach (ulong node in index.UnresolvedBoundaryNodes.Values.SelectMany(nodes => nodes).Distinct())
            if (!map.Nodes.TryGetValue(node, out var raw) || raw is not Node endpoint
                || new[] { endpoint.BackwardItem, endpoint.ForwardItem }.OfType<MapItem>()
                    .Any(item => !map.MapItems.ContainsKey(item.Uid) && !map.Filtered.Contains(item.Uid)))
                readFailures.Add(new(Hex(node), null, "Roundabout index needs an unread native boundary object."));
        var rings = index.Structures.SelectMany(structure => structure.PrefabUids).ToHashSet();
        output.WriteLine($"Identified {index.Structures.Count} roundabouts with {rings.Count} prefab members.");
        var projected = sources.Select(source => source with { Descriptor = permissions[source.Prefab.Uid].Descriptor }).ToArray();
        // This inventory is built from the physical placement and the permitted
        // native graph, independently of the planner's answers.
        var inventory = projected.SelectMany(Inventory).ToArray();
        var projectedByUid = projected.ToDictionary(source => source.Prefab.Uid);
        var planner = new JunctionV3Planner(projected, Connected, null, rings, uid => resource[uid], version);
        var rows = new List<Row>(inventory.Length);
        foreach (var item in inventory)
        {
            ulong uid = item.Source.Prefab.Uid;
            string model = resource[uid];
            bool performanceExempt = JunctionV3Planner.HasLanePerformanceExemption(model);
            string classification = "Passage";
            var sections = Array.Empty<JunctionV3Evidence>();
            JunctionV3Plan? plan = null;
            string? contract = null, failure = null;
            if (rings.Contains(uid)) classification = "Roundabout";
            else if (item.Crosses)
            {
                classification = "Junction";
                try
                {
                    plan = planner.Plan(uid, item.Entry);
                    if (!plan.Crosses && plan.Diagnostics.Count == 0) throw new JunctionOfflineContractException("native-conflict-inventory",
                        $"{model}, object {Hex(uid)}, approach {Hex(item.Entry)}", "The independent inventory reaches a crossing but the planner gave no section.");
                    sections = plan.Layouts.Values.Select(layout => layout.V3!).ToArray();
                    Verify(item, sections, version, projectedByUid, Connected);
                }
                catch (JunctionOfflineContractException exception)
                {
                    contract = exception.Contract; failure = exception.Message;
                    if (exception.Section is { } disputed) sections = [disputed];
                }
            }
            else if (item.Outlets.Count(exit => exit != item.Entry) >= 2) classification = "Ramp";
            rows.Add(new(Hex(uid), model, Hex(item.Entry), item.Outlets.Select(Hex).ToArray(), classification, sections, contract, failure)
            {
                LanePerformanceExempt = performanceExempt,
                LanePerformanceDiagnostics = performanceExempt ? plan?.Diagnostics.ToArray() ?? [] : null,
                OutletResults = performanceExempt ? item.Outlets.Select(ForOutlet).ToArray() : null
            });

            OutletResult ForOutlet(ulong outlet)
            {
                var selections = new List<SectionSelection>();
                if (plan is not null)
                    foreach (var (entry, layout) in plan.Layouts)
                    {
                        var available = layout.Lanes.Select((lane, index) => (lane, index))
                            .Where(pair => pair.lane.Exits.Contains(outlet)).Select(pair => pair.index + 1).ToArray();
                        if (available.Length > 0)
                            selections.Add(new(entry, layout.V3!.Section, layout.Lanes.Count, available, layout.Instruction(outlet)));
                    }
                string outcome = failure is not null ? "ContractFailure" : classification != "Junction" ? classification
                    : selections.Count > 0 ? "Section" : plan?.Crosses == true ? "NoSectionForOutlet" : "NoLegalSection";
                return new(Hex(outlet), outcome, selections.ToArray());
            }
        }
        int failures = rows.Count(row => row.Failure is not null);
        int expected = inventory.Sum(item => item.Outlets.Length);
        int results = rows.Sum(row => row.NativeOutlets.Length);
        int distinct = rows.SelectMany(row => row.NativeOutlets.Select(exit => (row.Prefab, row.Entry, exit))).Distinct().Count();
        var summary = new
        {
            GameVersion = version,
            Archives = archives.Select(Path.GetFileName),
            ExpectedSectors = sectors.Length,
            ReadSectors = map.Sectors.Count,
            PlacedPrefabs = prefabs.Length,
            RoundaboutMembers = rings.Count,
            ExpectedCombinations = expected,
            ResultCount = results,
            DistinctCombinations = distinct,
            LanePerformanceExemptCombinations = rows.Where(row => row.LanePerformanceExempt).Sum(row => row.OutletResults!.Length),
            Classification = rows.GroupBy(row => row.Classification).ToDictionary(group => group.Key, group => group.Sum(row => row.NativeOutlets.Length)),
            SectionSearchStepMeters = JunctionV3Planner.SearchStepMeters,
            SectionRefinementMeters = JunctionV3Planner.SectionPrecisionMeters,
            FailedApproaches = failures,
            Contracts = rows.Where(row => row.Contract is not null).GroupBy(row => row.Contract!)
                .ToDictionary(group => group.Key, group => group.Count()),
            ReadFailures = readFailures,
            SectorFailures = evidence.Failures,
            Results = rows
        };
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        using var file = File.Create(report);
        JsonSerializer.Serialize(file, summary, new JsonSerializerOptions { IncludeFields = true });
        output.WriteLine($"{results}/{expected} native approach/outlet combinations. {failures} approaches failed V3 contracts.");
        return failures == 0 && readFailures.Count == 0 && map.Sectors.Count == sectors.Length && evidence.Failures.Count == 0
            && results == expected && distinct == results ? 0 : 1;
    }

    private sealed record Approach(PrefabPermissionSource Source, ulong Entry, ulong[] Outlets, bool Crosses);
    private static IEnumerable<Approach> Inventory(PrefabPermissionSource source)
    {
        var prefab = source.Prefab; var descriptor = source.Descriptor;
        var controls = Enumerable.Range(0, prefab.Nodes.Count).Select(i => descriptor.Nodes[(i + prefab.Origin) % descriptor.Nodes.Count]).ToArray();
        var reachable = controls.Select(control => Reach(control.InputLines)).ToArray();
        var owners = Enumerable.Range(0, descriptor.NavCurves.Count).ToDictionary(curve => curve,
            curve => Enumerable.Range(0, controls.Length).Where(i => reachable[i].Contains(curve)).ToArray());
        var exits = Enumerable.Range(0, descriptor.NavCurves.Count).Where(curve => owners[curve].Length > 0)
            .ToDictionary(curve => curve, curve => new Lazy<int[]>(() => Outlets(Reach([curve]))));
        var crossings = new HashSet<int>();
        var records = descriptor.Intersections;
        for (int i = 0; i < records.Count; i++)
        {
            uint flags = records[i].Flags.Bits;
            int count = (int)((flags >> 4) & 15);
            if (count < 2 || i + count > records.Count) continue;
            if ((flags & 0x30000) == 0)
            {
                int[] group = records.Skip(i).Take(count).Select(hit => (int)hit.CurveId).ToArray();
                if (group.Distinct().Count() == count && group.All(owners.ContainsKey))
                    foreach (int first in group.Where(exits.ContainsKey))
                        if (group.Any(second => first != second && exits.ContainsKey(second)
                            && owners[first].Any(a => owners[second].Any(b => a != b))
                            && exits[first].Value.Any(a => exits[second].Value.Any(b => a != b)))) crossings.Add(first);
            }
            i += count - 1;
        }
        for (int i = 0; i < controls.Length; i++)
        {
            var outlets = Outlets(reachable[i]).Select(j => prefab.Nodes[j].Uid).Distinct().ToArray();
            if (outlets.Length > 0) yield return new(source, prefab.Nodes[i].Uid, outlets, reachable[i].Overlaps(crossings));
        }
        int[] Outlets(HashSet<int> set) => Enumerable.Range(0, controls.Length).Where(i => controls[i].OutputLines.Any(set.Contains)).ToArray();
        HashSet<int> Reach(IEnumerable<int> roots)
        {
            var pending = new Queue<int>(roots.Where(id => id >= 0));
            var seen = new HashSet<int>();
            while (pending.TryDequeue(out int id))
                if (seen.Add(id)) foreach (int next in descriptor.NavCurves[id].NextLines) pending.Enqueue(next);
            return seen;
        }
    }

    private static void Verify(Approach item, JunctionV3Evidence[] sections, string version,
        IReadOnlyDictionary<ulong, PrefabPermissionSource> projected, Func<ulong, IReadOnlyList<MapItem>> connected)
    {
        ulong root = item.Source.Prefab.Uid;
        string context = $"map {version}, prefab {Hex(root)}, approach {Hex(item.Entry)}";
        var roots = new HashSet<JunctionNativeInterface>();
        var visited = new HashSet<JunctionNativeInterface>();
        var pending = new Stack<JunctionNativeInterface>();
        var scope = new HashSet<ulong> { root };
        var seams = new Dictionary<ulong, NativeLaneSeam>();
        pending.Push(new(root, item.Entry));
        while (pending.TryPop(out var port))
        {
            if (!visited.Add(port)) continue;
            var source = projected[port.Object];
            var side = NativeLaneSeamIndex.Ports(source.Prefab, source.Descriptor, port.Node);
            var headings = side.Inputs.Select(input => XZ(Vector3.Transform(-Vector3.UnitZ, source.Descriptor.NavCurves[input.Curve].StartRotation))).ToArray();
            if (headings.All(a => headings.All(b => Angle(a, b) <= 10.000001)))
            { roots.Add(port); continue; }
            if (connected(port.Node).Where(other => other.Uid != port.Object).SingleOrDefault() is not Prefab predecessor)
                throw Failure("audit-component", $"Wide interface {port.Node:X16} has no upstream prefab.");
            var previous = projected[predecessor.Uid];
            var before = NativeLaneSeamIndex.Ports(predecessor, previous.Descriptor, port.Node);
            var seam = NativeLaneSeamIndex.Match(port.Node, before, side);
            seams[port.Node] = seam;
            scope.Add(predecessor.Uid);
            var links = seam.Pairs.Where(pair => pair.From == predecessor.Uid && pair.To == port.Object).ToArray();
            var ends = before.Outputs.Where(output => links.Any(link => link.ExitSlot == output.Slot)).Select(output => output.Curve);
            var edges = previous.Descriptor.NavCurves.SelectMany((curve, id) => curve.NextLines.Select(next => (next, id)))
                .ToLookup(row => row.next, row => row.id);
            var required = new HashSet<int>();
            var reverse = new Stack<int>(ends);
            while (reverse.TryPop(out int current))
                if (required.Add(current)) foreach (int prior in edges[current]) reverse.Push(prior);
            foreach (var node in predecessor.Nodes)
                if (Control(previous, node.Uid).InputLines.Any(required.Contains)) pending.Push(new(predecessor.Uid, node.Uid));
        }
        roots.RemoveWhere(port => seams.ContainsKey(port.Node));
        var joined = seams.Values.SelectMany(seam => seam.Pairs.Select(pair =>
        {
            var from = pair.From == seam.First.Prefab ? seam.First : seam.Second;
            var to = pair.To == seam.First.Prefab ? seam.First : seam.Second;
            return (From: new JunctionNativeCurve(pair.From, from.Outputs.Single(port => port.Slot == pair.ExitSlot).Curve),
                To: new JunctionNativeCurve(pair.To, to.Inputs.Single(port => port.Slot == pair.EntrySlot).Curve));
        })).ToLookup(edge => edge.From, edge => edge.To);
        var targetPorts = scope.SelectMany(uid => projected[uid].Prefab.Nodes.Where(node => !seams.ContainsKey(node.Uid))
            .SelectMany(node => Control(projected[uid], node.Uid).OutputLines.Where(index => index >= 0)
                .Select(index => (Curve: new JunctionNativeCurve(uid, index), Exit: node.Uid)))).ToLookup(port => port.Curve, port => port.Exit);
        var placement = scope.ToDictionary(uid => uid, uid =>
        {
            PrefabPlacement.TryCreate(projected[uid].Prefab, projected[uid].Descriptor, out var value);
            return value;
        });
        var origin = item.Source.Prefab.Nodes[0].Position;
        var geom = new Dictionary<JunctionNativeCurve, NativeLaneCurve>();
        foreach (var section in sections)
        {
            if (!scope.SetEquals(section.Objects) || !roots.Contains(section.Entry) || section.ReverseMeters < 0 || section.Lanes.Length == 0)
                throw Failure("audit-component", $"Expected objects [{string.Join(',', scope.Select(Hex))}], actual [{string.Join(',', section.Objects.Select(Hex))}], section {section.Section}.");
            var lanes = section.Lanes;
            int pointIndex = Array.IndexOf(section.ReferencePath, section.Section.Curve);
            int conflictIndex = Array.IndexOf(section.ReferencePath, section.Conflict.Curve);
            if (pointIndex < 0 || conflictIndex < pointIndex
                || !section.ReferencePath.Zip(section.ReferencePath.Skip(1)).All(pair => Next(pair.First).Contains(pair.Second)))
                throw Failure("audit-reference-path", $"Section {section.Section} does not precede conflict {section.Conflict} on its native reference.");
            double ExpectedStation(int index, float parameter)
                => section.ReferencePath.Take(index).Sum(key => (double)projected[key.Object].Descriptor.NavCurves[key.Curve].Length)
                    + parameter * projected[section.ReferencePath[index].Object].Descriptor.NavCurves[section.ReferencePath[index].Curve].Length;
            double reversed = ExpectedStation(conflictIndex, section.Conflict.Parameter) - ExpectedStation(pointIndex, section.Section.Parameter);
            if (Math.Abs(reversed - section.ReverseMeters) > .002)
                throw Failure("audit-reverse-interval", $"Native extent {reversed:F6} m does not match reported {section.ReverseMeters:F6} m.");
            var line = Geometry(section.Section.Curve);
            Vector3 center = line.Position(section.Section.Parameter);
            Vector2 heading = Vector2.Normalize(XZ(line.Tangent(section.Section.Parameter)));
            var normal = new Vector3(heading.X, 0, heading.Y);
            var right = new Vector3(-heading.Y, 0, heading.X);
            var entry = projected[section.Entry.Object];
            var input = Control(entry, section.Entry.Node).InputLines.Where(index => index >= 0)
                .Select(index => new JunctionNativeCurve(section.Entry.Object, index)).ToHashSet();
            var referenceOutputs = ReachOutlets(input);
            if (!lanes.SelectMany(lane => lane.Exits).ToHashSet().SetEquals(referenceOutputs))
                throw Failure("audit-outlet-coverage", $"Section {section.Section}, expected [{string.Join(',', referenceOutputs.Select(Hex))}].");
            var directions = new List<Vector2>();
            double last = double.NegativeInfinity;
            foreach (var lane in lanes)
            {
                var laneOutlets = ReachOutlets(lane.Samples.Select(sample => sample.Path[sample.PointIndex]).Distinct());
                if (!lane.Exits.ToHashSet().SetEquals(lane.Samples.Select(sample => sample.Exit))
                    || !lane.Exits.ToHashSet().SetEquals(laneOutlets))
                    throw Failure("audit-lane-reachability", $"Section {section.Section}, lane {lane.Point}, expected [{string.Join(',', laneOutlets.Select(Hex))}].");
                foreach (var sample in lane.Samples)
                {
                    if (!input.Contains(sample.Path[0]) || !targetPorts[sample.Path[^1]].Contains(sample.Exit)
                        || !sample.Path.Zip(sample.Path.Skip(1)).All(pair => Next(pair.First).Contains(pair.Second))
                        || sample.LastScannedIndex < sample.PointIndex
                        || sample.ConflictIndex >= 0 && (sample.PointIndex > sample.ConflictIndex
                            || sample.PointIndex == sample.ConflictIndex && sample.Parameter > sample.ConflictParameter + .0001))
                        throw Failure("audit-native-path", $"Section {section.Section}, unproven path [{string.Join(',', sample.Path)}].");
                    var curve = Geometry(sample.Path[sample.PointIndex]);
                    var relative = curve.Position(sample.Parameter) - center;
                    var direction = XZ(curve.Tangent(sample.Parameter));
                    if (Math.Abs(Vector3.Dot(relative, normal)) > .001 || Math.Abs(relative.Y) > 1.0001
                        || Vector2.Dot(direction, heading) <= 0)
                        throw Failure("audit-native-intersection", $"Lane {lane.Point} does not lie on the same-level forward section {section.Section}.");
                    directions.Add(direction);
                }
                double offset = Vector3.Dot(Geometry(lane.Point.Curve).Position(lane.Point.Parameter) - center, right);
                if (Math.Abs(offset - lane.Lateral) > .001 || offset - last < 3.00)
                    throw Failure("audit-lateral-order", $"Section {section.Section}, raw lateral spacing {offset - last:F6} m.");
                last = offset;
            }
            if (directions.Any(a => directions.Any(b => Angle(a, b) > 10.000001)))
                throw Failure("audit-heading-spread", $"Section {section.Section} exceeds 10 degrees.");
        }

        HashSet<ulong> ReachOutlets(IEnumerable<JunctionNativeCurve> starts)
        {
            var result = new HashSet<ulong>();
            var visited = new HashSet<JunctionNativeCurve>();
            var remaining = new Queue<JunctionNativeCurve>(starts);
            while (remaining.TryDequeue(out var curve))
            {
                if (!visited.Add(curve)) continue;
                if (targetPorts.Contains(curve)) result.UnionWith(targetPorts[curve]);
                else foreach (var next in Next(curve)) remaining.Enqueue(next);
            }
            return result;
        }
        IEnumerable<JunctionNativeCurve> Next(JunctionNativeCurve curve)
            => projected[curve.Object].Descriptor.NavCurves[curve.Curve].NextLines
                .Select(index => new JunctionNativeCurve(curve.Object, index)).Concat(joined[curve]);
        NativeLaneCurve Geometry(JunctionNativeCurve key)
        {
            if (geom.TryGetValue(key, out var geometry)) return geometry;
            var source = projected[key.Object];
            var native = source.Descriptor.NavCurves[key.Curve];
            var p = placement[key.Object];
            Vector3 Relative(Vector3 point) => source.Prefab.Nodes[0].Position - origin
                + p.ToWorldDirection(point - p.ControlNodes[0].Position);
            return geom[key] = new(key.Curve, Relative(native.StartPosition), Relative(native.EndPosition),
                p.ToWorldDirection(Vector3.Transform(-Vector3.UnitZ, native.StartRotation)) * native.Length,
                p.ToWorldDirection(Vector3.Transform(-Vector3.UnitZ, native.EndRotation)) * native.Length, [], []);
        }
        JunctionOfflineContractException Failure(string contract, string detail) => new(contract, context, detail);
    }

    private static ControlNode Control(PrefabPermissionSource source, ulong node)
    {
        int index = Enumerable.Range(0, source.Prefab.Nodes.Count).Single(i => source.Prefab.Nodes[i].Uid == node);
        return source.Descriptor.Nodes[(index + source.Prefab.Origin) % source.Descriptor.Nodes.Count];
    }
    private static Vector2 XZ(Vector3 tangent) => new(tangent.X, tangent.Z);
    private static double Angle(Vector2 a, Vector2 b) => Math.Abs(Math.Atan2((double)a.X * b.Y - (double)a.Y * b.X,
        (double)a.X * b.X + (double)a.Y * b.Y)) * 180 / Math.PI;

    private static string Hex(ulong value) => value.ToString("X16");
}
