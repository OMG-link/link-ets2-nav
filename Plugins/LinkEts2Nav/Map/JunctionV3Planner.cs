using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

public sealed class JunctionOfflineContractException(string contract, string context, string evidence)
    : NavigationContractException($"Offline contract violation [{contract}] {context}. {evidence} Reproduce with scripts/audit-junction-lanes.ps1.")
{
    public string Contract { get; } = contract;
    public string Evidence { get; } = evidence;
    internal JunctionV3Evidence? Section { get; init; }
}

internal readonly record struct JunctionNativeCurve(ulong Object, int Curve)
{
    public override string ToString() => $"{Object:X16}:{Curve}";
}

internal readonly record struct JunctionNativeInterface(ulong Object, ulong Node);

internal sealed record JunctionV3Section(JunctionNativeCurve Curve, float Parameter);
internal sealed record JunctionV3Lane(JunctionV3Section Point, double Lateral, Vector2 Heading,
    ulong[] Exits, JunctionV3PathSample[] Samples);
internal sealed record JunctionV3PathSample(JunctionNativeCurve[] Path, ulong Exit, int PointIndex,
    float Parameter, int ConflictIndex, float ConflictParameter, int LastScannedIndex, float LastScannedParameter);
internal sealed record JunctionV3Evidence(ulong[] Objects, JunctionNativeInterface Entry, JunctionV3Section Conflict,
    JunctionV3Section Section, double ReverseMeters, JunctionNativeCurve[] ReferencePath, JunctionV3Lane[] Lanes);
internal sealed record JunctionV3Diagnostic(string Contract, string Detail, JunctionNativeInterface Entry);
internal sealed record JunctionV3Plan(IReadOnlyDictionary<JunctionNativeInterface, JunctionLaneLayout> Layouts,
    MissingMapObjects? Missing = null, IReadOnlySet<ulong>? InternalNodes = null)
{
    internal bool Crosses => Layouts.Count > 0;
    internal IReadOnlyList<JunctionV3Diagnostic> Diagnostics { get; init; } = [];
}

internal sealed class JunctionV3Planner(IEnumerable<PrefabPermissionSource> sources,
    Func<ulong, IReadOnlyList<MapItem>> connected, Func<ulong, MapQueryIssue>? missing,
    IReadOnlySet<ulong> roundabouts, Func<ulong, string> resource, string mapVersion)
{
    internal const double MinimumSpacing = 3.00;
    internal const double MaximumHeadingDegrees = 10;
    internal const double SearchStepMeters = .15;
    internal const double SectionPrecisionMeters = .001;
    // Separate neighboring deck levels, allowing crossfall on the approach.
    internal const float SameLevelMeters = 1.0f;
    private const double CoincidentMeters = .05;
    private readonly Dictionary<ulong, PrefabPermissionSource> sources = sources.ToDictionary(source => source.Prefab.Uid);
    private readonly Dictionary<ulong, Part> parts = [];
    private readonly Dictionary<(ulong, ulong, ulong), NativeLaneSeam> seams = [];

    internal static bool HasLanePerformanceExemption(string resource)
        => Path.GetFileName(resource) is "hw_2-2_x_road_1_t_large.ppd" or "hw_2-2_x_road_1_t_large_uk.ppd";

    private sealed class Part(PrefabPermissionSource source)
    {
        internal Prefab Prefab => source.Prefab;
        internal PrefabDescriptor Descriptor => source.Descriptor;
        internal PrefabPlacement Placement { get; } = Place(source);
        internal PrefabJunctionInfo Junction { get; } = PrefabJunctionClassifier.Analyze(source.Descriptor, out _);
        private readonly Dictionary<int, HashSet<int>> reachable = [];
        internal int Index(ulong node) => Enumerable.Range(0, Prefab.Nodes.Count).Single(index => Prefab.Nodes[index].Uid == node);
        internal HashSet<int> Reach(int index)
        {
            if (!reachable.TryGetValue(index, out var result))
                reachable[index] = result = PrefabLaneTopology.ReachableCurves(Descriptor, Placement.ControlNodes[index].InputLines.Where(curve => curve >= 0));
            return result;
        }
        private static PrefabPlacement Place(PrefabPermissionSource source)
        {
            PrefabPlacement.TryCreate(source.Prefab, source.Descriptor, out var placement);
            return placement;
        }
    }

    internal JunctionV3Plan Plan(ulong prefab, ulong entry) => Build(prefab, entry);

    private Part Get(ulong uid)
    {
        if (!parts.TryGetValue(uid, out var part)) parts.Add(uid, part = new(sources[uid]));
        return part;
    }

    private JunctionV3Plan Build(ulong root, ulong entry)
    {
        const string Upstream = "wide-interface-upstream";
        var empty = new Dictionary<JunctionNativeInterface, JunctionLaneLayout>();
        if (roundabouts.Contains(root)) return new(empty);
        var part = Get(root);
        if (part.Junction.CrossingCount == 0) return new(empty);
        var local = part.Reach(part.Index(entry));
        PrefabJunctionClassifier.Analyze(part.Descriptor, out var crossings);
        if (!crossings.Any(hit => local.Contains((int)hit.CurveId))) return new(empty);

        string context = $"map {mapVersion}, prefab {root:X16} ({resource(root)}), approach {entry:X16}";
        var included = new Dictionary<ulong, Part> { { root, part } };
        var connections = new Dictionary<ulong, NativeLaneSeam>();
        var interfaces = new Queue<JunctionNativeInterface>();
        var visited = new HashSet<JunctionNativeInterface>();
        var ingress = new HashSet<JunctionNativeInterface>();
        interfaces.Enqueue(new(root, entry));
        while (interfaces.TryDequeue(out var port))
        {
            if (!visited.Add(port)) continue;
            Part downstream = Get(port.Object);
            int index = downstream.Index(port.Node);
            var inputs = downstream.Placement.ControlNodes[index].InputLines.Where(curve => curve >= 0).Distinct().ToArray();
            var headings = inputs.Select(curve => Horizontal(Forward(downstream.Descriptor.NavCurves[curve].StartRotation))).ToArray();
            if (headings.Any(heading => heading == Vector2.Zero))
                throw Fail("interface-heading", context, $"Object {port.Object:X16}, node {port.Node:X16}, curves [{string.Join(',', inputs)}].");
            double spread = HeadingSpread(headings);
            if (spread <= MaximumHeadingDegrees + 1e-6)
            {
                ingress.Add(port);
                continue;
            }

            string details = $"object {port.Object:X16}, interface {port.Node:X16}, input curves [{string.Join(',', inputs)}], spread {spread:F6} deg";
            var adjacent = connected(port.Node).Where(item => item.Uid != port.Object).DistinctBy(item => item.Uid).ToArray();
            if (adjacent.Length == 0 && missing?.Invoke(port.Node) is MissingMapObjects dependency)
                return new(empty, dependency);
            if (adjacent.Length != 1 || adjacent[0] is not Prefab upstream || roundabouts.Contains(upstream.Uid))
                throw Fail(Upstream, context, $"{details}. Upstream objects [{string.Join(',', adjacent.Select(item => $"{item.Uid:X16}/{item.GetType().Name}"))}].");
            if (!sources.ContainsKey(upstream.Uid))
            {
                if (missing?.Invoke(port.Node) is MissingMapObjects unavailable) return new(empty, unavailable);
                throw Fail(Upstream, context, $"{details}. Upstream prefab {upstream.Uid:X16} has no loaded native descriptor.");
            }
            Part first = Get(upstream.Uid);
            NativeLaneSeam seam;
            var key = (port.Node, upstream.Uid, port.Object);
            try
            {
                if (!seams.TryGetValue(key, out seam!))
                    seams.Add(key, seam = NativeLaneSeamIndex.Match(port.Node,
                        NativeLaneSeamIndex.Ports(upstream, first.Descriptor, port.Node),
                        NativeLaneSeamIndex.Ports(downstream.Prefab, downstream.Descriptor, port.Node)));
            }
            catch (NavigationContractException error)
            { throw Fail("unique-native-lane-seam", context, $"{details}. {error.Message}"); }
            var targetSide = seam.Second;
            var required = targetSide.Inputs.Where(input => inputs.Contains(input.Curve)).ToArray();
            var matches = seam.Pairs.Where(pair => pair.From == upstream.Uid && pair.To == port.Object).ToArray();
            if (required.Any(input => matches.Count(pair => pair.EntrySlot == input.Slot) != 1))
                throw Fail("unique-native-lane-seam", context, $"{details}. Upstream {upstream.Uid:X16}, matched slots [{string.Join(',', matches.Select(p => $"{p.ExitSlot}->{p.EntrySlot}"))}].");
            connections[port.Node] = seam;
            included[upstream.Uid] = first;
            var expected = matches.Select(pair => seam.First.Outputs.Single(output => output.Slot == pair.ExitSlot).Curve).ToHashSet();
            for (int n = 0; n < first.Prefab.Nodes.Count; n++)
                if (first.Reach(n).Overlaps(expected)) interfaces.Enqueue(new(upstream.Uid, first.Prefab.Nodes[n].Uid));
        }
        ingress.RemoveWhere(port => connections.ContainsKey(port.Node));
        if (ingress.Count == 0) throw Fail(Upstream, context, "Expansion has no external directed approach.");

        var graph = new Graph(included, connections, part);
        var diagnostics = new List<JunctionV3Diagnostic>();
        var lanePerformanceDiagnostics = HasLanePerformanceExemption(resource(root)) ? diagnostics : null;
        var layouts = new Dictionary<JunctionNativeInterface, JunctionLaneLayout>();
        foreach (var port in ingress.OrderBy(port => port.Object).ThenBy(port => port.Node))
        {
            var layout = graph.Scan(port, new(root, entry), context, lanePerformanceDiagnostics);
            if (layout is not null) layouts.Add(port, layout);
        }
        if (layouts.Count == 0 && diagnostics.Count == 0) throw Fail("reachable-native-conflict", context,
            $"Merged objects [{string.Join(',', included.Keys.Select(uid => $"{uid:X16}"))}] have no external approach reaching the original conflict.");
        return new(layouts, InternalNodes: connections.Keys.ToHashSet()) { Diagnostics = diagnostics };
    }

    private sealed class Graph
    {
        private sealed record Curve(NativeLaneCurve Geometry, float Length, int[] Next);
        private sealed record Movement(int[] Curves, ulong Exit, double[] Stations, int ConflictIndex, float ConflictParameter)
        {
            internal bool Crosses => ConflictIndex >= 0;
        }
        private readonly record struct Sample(int Index, float Parameter, Vector3 Position, Vector2 Heading);
        private readonly Dictionary<JunctionNativeCurve, int> ids = [];
        private readonly JunctionNativeCurve[] keys;
        private readonly Curve[] curves;
        private readonly Dictionary<JunctionNativeInterface, int[]> entries = [];
        private readonly Dictionary<JunctionNativeInterface, int[]> allInputs = [];
        private readonly ILookup<int, ulong> outlets;
        private readonly ILookup<int, Intersection> conflicts;
        private readonly Vector3 origin;
        private readonly ulong[] objects;
        private readonly Dictionary<int, HashSet<JunctionNativeInterface>> owners = [];

        internal Graph(Dictionary<ulong, Part> parts, Dictionary<ulong, NativeLaneSeam> seams, Part root)
        {
            origin = root.Prefab.Nodes[0].Position;
            objects = parts.Keys.Order().ToArray();
            foreach (var part in parts.Values)
                for (int i = 0; i < part.Descriptor.NavCurves.Count; i++) ids.Add(new(part.Prefab.Uid, i), ids.Count);
            keys = ids.Keys.ToArray();
            var joins = new List<(int From, int To)>();
            foreach (var seam in seams.Values)
                foreach (var pair in seam.Pairs)
                {
                    var from = pair.From == seam.First.Prefab ? seam.First : seam.Second;
                    var to = pair.To == seam.First.Prefab ? seam.First : seam.Second;
                    joins.Add((ids[new(pair.From, from.Outputs.Single(output => output.Slot == pair.ExitSlot).Curve)],
                        ids[new(pair.To, to.Inputs.Single(input => input.Slot == pair.EntrySlot).Curve)]));
                }
            var next = joins.ToLookup(join => join.From, join => join.To);
            curves = keys.Select((key, index) =>
            {
                var part = parts[key.Object]; var curve = part.Descriptor.NavCurves[key.Curve]; var placement = part.Placement;
                Vector3 start = Relative(curve.StartPosition), end = Relative(curve.EndPosition);
                int[] edges = curve.NextLines.Select(line => ids[new(key.Object, line)]).Concat(next[index]).Distinct().ToArray();
                return new Curve(new(index, start, end, placement.ToWorldDirection(Forward(curve.StartRotation)) * curve.Length,
                    placement.ToWorldDirection(Forward(curve.EndRotation)) * curve.Length, edges, []), curve.Length, edges);
                Vector3 Relative(Vector3 point) => part.Prefab.Nodes[0].Position - origin
                    + placement.ToWorldDirection(point - placement.ControlNodes[0].Position);
            }).ToArray();
            var exits = new List<(int Curve, ulong Node)>();
            foreach (var part in parts.Values)
                for (int n = 0; n < part.Prefab.Nodes.Count; n++)
                {
                    ulong node = part.Prefab.Nodes[n].Uid;
                    int Id(int curve) => ids[new(part.Prefab.Uid, curve)];
                    var control = part.Placement.ControlNodes[n];
                    var key = new JunctionNativeInterface(part.Prefab.Uid, node);
                    var inputs = control.InputLines.Where(curve => curve >= 0).Distinct().Select(Id).ToArray();
                    if (inputs.Length > 0) allInputs.Add(key, inputs);
                    if (seams.ContainsKey(node)) continue;
                    if (inputs.Length > 0) entries.Add(key, inputs);
                    exits.AddRange(control.OutputLines.Where(curve => curve >= 0).Distinct().Select(curve => (Id(curve), node)));
                }
            outlets = exits.ToLookup(exit => exit.Curve, exit => exit.Node);
            foreach (var (entry, starts) in entries)
                foreach (int curve in Reach(starts, id => curves[id].Next))
                {
                    if (!owners.TryGetValue(curve, out var set)) owners.Add(curve, set = []);
                    set.Add(entry);
                }
            var previous = curves.SelectMany((curve, i) => curve.Next.Select(to => (to, i))).ToLookup(edge => edge.to, edge => edge.i);
            var ends = new Dictionary<int, HashSet<ulong>>();
            foreach (var group in exits.GroupBy(exit => exit.Node))
                foreach (int id in Reach(group.Select(exit => exit.Curve), id => previous[id]))
                {
                    if (!ends.TryGetValue(id, out var set)) ends.Add(id, set = []);
                    set.Add(group.Key);
                }
            var records = new List<(int Id, Intersection Hit)>();
            foreach (var part in parts.Values)
            {
                var hits = part.Descriptor.Intersections;
                for (int i = 0; i < hits.Count; i++)
                {
                    uint flags = hits[i].Flags.Bits;
                    int count = (int)((flags >> 4) & 15);
                    if (count < 2 || i + count > hits.Count) continue;
                    if ((flags & 0x30000) == 0)
                    {
                        var group = hits.Skip(i).Take(count).Where(hit => ids.ContainsKey(new(part.Prefab.Uid, (int)hit.CurveId)))
                            .Select(hit => (Id: ids[new(part.Prefab.Uid, (int)hit.CurveId)], Hit: hit)).ToArray();
                        if (group.Select(row => row.Id).Distinct().Count() == count)
                            records.AddRange(group.Where(a => group.Any(b => a.Id != b.Id && DistinctOwners(owners, a.Id, b.Id) && DistinctOwners(ends, a.Id, b.Id))));
                    }
                    i += count - 1;
                }
            }
            conflicts = records.ToLookup(row => row.Id, row => row.Hit);
        }

        private static bool DistinctOwners<T>(Dictionary<int, HashSet<T>> values, int a, int b)
            => values.TryGetValue(a, out var first) && values.TryGetValue(b, out var second)
                && first.Any(lhs => second.Any(rhs => !EqualityComparer<T>.Default.Equals(lhs, rhs)));

        internal JunctionLaneLayout? Scan(JunctionNativeInterface entry, JunctionNativeInterface root, string context,
            List<JunctionV3Diagnostic>? lanePerformanceDiagnostics)
        {
            var paths = Movements(entry);
            if (objects.Length > 1)
            {
                // An external ingress must actually feed the requested root interface.
                if (!allInputs.TryGetValue(root, out var rootCurves) || !paths.Any(path => path.Curves.Any(rootCurves.Contains)))
                    return null;
            }
            var reference = paths.Where(path => path.Crosses).OrderBy(ConflictStation).ThenBy(path => path.Curves, CurveOrder()).FirstOrDefault();
            if (reference is null) return null;
            double start = ConflictStation(reference);
            var furthest = new Sample?[paths.Length];
            var current = new Sample[paths.Length];
            string diagnostic = "";
            double invalid = start;
            var point = Locate(reference, start);
            if (Evaluate(point, 0) is { } initial) return initial;
            for (double distance = Math.Min(SearchStepMeters, start); distance > 0; distance = Math.Min(start, distance + SearchStepMeters))
            {
                double station = start - distance;
                if (Evaluate(Locate(reference, station), distance) is { } legal)
                {
                    double good = station, bad = invalid;
                    while (bad - good > SectionPrecisionMeters)
                    {
                        double middle = (good + bad) / 2;
                        if (Evaluate(Locate(reference, middle), start - middle) is { } refined)
                        { good = middle; legal = refined; }
                        else bad = middle;
                    }
                    return Complete(Evaluate(Locate(reference, good), start - good) ?? legal);
                }
                if (station <= 0) break;
                invalid = station;
            }
            RecordLaneFinding("first-legal-cross-section", $"External approach {entry.Object:X16}/{entry.Node:X16}, objects "
                + $"[{string.Join(',', objects.Select(uid => $"{uid:X16}"))}], conflict {keys[reference.Curves[reference.ConflictIndex]]}@{reference.ConflictParameter:F6}, "
                + $"searched {start:F3} m to entry; {diagnostic}.");
            return null;

            void RecordLaneFinding(string contract, string detail, JunctionV3Evidence? section = null)
            {
                if (lanePerformanceDiagnostics is null)
                    throw new JunctionOfflineContractException(contract, context, detail) { Section = section };
                lanePerformanceDiagnostics.Add(new(contract, detail, entry));
            }

            JunctionLaneLayout? Evaluate((int Index, float Parameter) where, double reversed)
            {
                var curve = curves[reference.Curves[where.Index]].Geometry;
                Vector3 section = curve.Position(where.Parameter);
                Vector2 heading = Horizontal(curve.Tangent(where.Parameter));
                if (heading == Vector2.Zero) return null;
                var normal = new Vector3(heading.X, 0, heading.Y);
                bool all = true;
                for (int i = 0; i < paths.Length; i++)
                {
                    if (Intersect(paths[i], entry, section, normal) is not { } sample)
                    {
                        diagnostic = $"no same-level positive intersection for exit {paths[i].Exit:X16} on [{string.Join(',', paths[i].Curves.Select(id => keys[id]))}]";
                        all = false; continue;
                    }
                    current[i] = sample;
                    if (furthest[i] is not { } prior || After(sample, prior)) furthest[i] = sample;
                }
                if (!all) return null;
                var lateralAxis = new Vector3(-heading.Y, 0, heading.X);
                var groups = new List<List<int>>();
                foreach (int i in Enumerable.Range(0, paths.Length).OrderBy(i => Vector3.Dot(current[i].Position - section, lateralAxis)))
                {
                    var group = groups.FirstOrDefault(group => group.Any(j => SameLane(paths[i], current[i], paths[j], current[j])));
                    if (group is null) groups.Add([i]); else group.Add(i);
                }
                var positions = groups.Select(group => Vector3.Dot(current[group[0]].Position - section, lateralAxis)).ToArray();
                double gap = positions.Zip(positions.Skip(1), (a, b) => (double)b - a).DefaultIfEmpty(double.PositiveInfinity).Min();
                double spread = HeadingSpread(groups.SelectMany(group => group.Select(i => current[i].Heading)).ToArray());
                diagnostic = $"section {keys[reference.Curves[where.Index]]}@{where.Parameter:F6}, minimum spacing {gap:F6} m, heading spread {spread:F6} deg";
                if (gap < MinimumSpacing || spread > MaximumHeadingDegrees + 1e-6) return null;
                var lanes = groups.Select((group, n) =>
                {
                    int i = group[0]; var sample = current[i];
                    return new JunctionV3Lane(new(keys[paths[i].Curves[sample.Index]], sample.Parameter), positions[n], sample.Heading,
                        group.Select(i => paths[i].Exit).Distinct().Order().ToArray(), group.Select(i => Proof(i)).ToArray());
                }).ToArray();
                var facts = new JunctionV3Evidence(objects, entry,
                    new(keys[reference.Curves[reference.ConflictIndex]], reference.ConflictParameter),
                    new(keys[reference.Curves[where.Index]], where.Parameter), reversed,
                    reference.Curves.Select(id => keys[id]).ToArray(), lanes);
                var layout = new JunctionLaneLayout(JunctionLaneBoundary.Conflict, lanes.Select((lane, n) =>
                    new JunctionLane(lane.Point.Curve.Curve, current[groups[n][0]].Position + origin, lane.Lateral, lane.Exits.ToHashSet())).ToArray())
                {
                    Approach = entry.Node,
                    MapContext = context,
                    SectionPoint = section + origin,
                    SectionDirection = normal,
                    V3 = facts
                };
                return reversed == 0 ? Complete(layout) : layout;
            }

            JunctionV3PathSample Proof(int i)
            {
                var selected = current[i]; var path = paths[i]; var last = furthest[i] ?? selected;
                return new(path.Curves.Select(id => keys[id]).ToArray(), path.Exit, selected.Index, selected.Parameter,
                    path.ConflictIndex, path.ConflictParameter, last.Index, last.Parameter);
            }

            JunctionLaneLayout Complete(JunctionLaneLayout layout)
            {
                var facts = layout.V3!;
                var exits = facts.Lanes.SelectMany(lane => lane.Exits).ToHashSet();
                if (!exits.SetEquals(paths.Select(path => path.Exit)))
                    throw Fail("native-outlet-coverage", context, $"Approach {entry.Node:X16}, section {facts.Section}, outlets [{string.Join(',', exits.Select(uid => $"{uid:X16}"))}].");
                if (facts.ReverseMeters > 0)
                    foreach (string detail in FindMerges(facts).Distinct())
                        RecordLaneFinding("forward-merge-in-reverse-scan", detail, facts);
                return layout;
            }
        }

        private IEnumerable<string> FindMerges(JunctionV3Evidence evidence)
        {
            var arrivals = new Dictionary<JunctionNativeCurve, List<(JunctionNativeCurve Curve, float Before, int Lane)>>();
            foreach (var (lane, laneIndex) in evidence.Lanes.Select((lane, index) => (lane, index)))
                foreach (var sample in lane.Samples)
                    for (int i = sample.PointIndex + 1; i <= sample.LastScannedIndex; i++)
                    {
                        var previous = sample.Path[i - 1];
                        float remaining = curves[ids[previous]].Length * (i == sample.PointIndex + 1 ? 1 - sample.Parameter : 1);
                        if (remaining <= SectionPrecisionMeters) continue;
                        if (!arrivals.TryGetValue(sample.Path[i], out var incoming)) arrivals.Add(sample.Path[i], incoming = []);
                        incoming.Add((previous, remaining, laneIndex));
                    }
            foreach (var (target, incoming) in arrivals)
                foreach (var a in incoming.Distinct())
                    foreach (var b in incoming.Distinct())
                    {
                        if (ids[a.Curve] >= ids[b.Curve]) continue;
                        var one = curves[ids[a.Curve]]; var two = curves[ids[b.Curve]];
                        // Measure the approach to this junction only over the
                        // common interval that the two reverse traces visited.
                        float distance = Math.Min(a.Before, b.Before);
                        float tolerance = a.Lane == b.Lane ? (float)MinimumSpacing : (float)CoincidentMeters;
                        Vector3 A(float meters) => one.Geometry.Position(1 - meters / one.Length);
                        Vector3 B(float meters) => two.Geometry.Position(1 - meters / two.Length);
                        int checkpoints = Math.Max(1, (int)Math.Ceiling(distance / .15));
                        float separation = Enumerable.Range(1, checkpoints).Max(index =>
                        {
                            float meters = distance * index / checkpoints;
                            return Vector3.Distance(A(meters), B(meters));
                        });
                        if (separation < tolerance) continue;
                        yield return $"Approach {evidence.Entry.Node:X16}, section {evidence.Section}, conflict {evidence.Conflict}, "
                            + $"[{a.Curve}, {b.Curve}] -> {target}, inspected {distance:F6} m before confluence, lane ranks {a.Lane + 1}/{b.Lane + 1}, separation {separation:F6} m.";
                    }
        }

        private bool SameLane(Movement a, Sample pa, Movement b, Sample pb)
        {
            int x = a.Curves[pa.Index], y = b.Curves[pb.Index];
            if (x == y) return true;
            if (Vector3.Distance(pa.Position, pb.Position) > CoincidentMeters || Dot(pa.Heading, pb.Heading) < .9998) return false;
            if (a.Curves.Take(pa.Index).Intersect(b.Curves.Take(pb.Index)).Any() || curves[x].Next.Contains(y) || curves[y].Next.Contains(x)) return true;
            return curves[x].Geometry.Start == curves[y].Geometry.Start && curves[x].Geometry.End == curves[y].Geometry.End;
        }

        private Sample? Intersect(Movement path, JunctionNativeInterface entry, Vector3 point, Vector3 normal)
        {
            int last = path.Crosses ? path.ConflictIndex : path.Curves.Length - 1;
            for (int i = 0; i <= last; i++)
            {
                int id = path.Curves[i]; var curve = curves[id].Geometry;
                // A bypass is searched on its native approach, up to the first
                // confluence with another external approach.
                if (!path.Crosses && i > 0 && owners.TryGetValue(id, out var origins) && origins.Any(origin => origin != entry)) break;
                float limit = path.Crosses && i == last ? path.ConflictParameter : 1;
                foreach (float t in PositiveIntersections(curve, point, normal, limit))
                {
                    var position = curve.Position(t);
                    if (Math.Abs(position.Y - point.Y) > SameLevelMeters) continue;
                    return new(i, t, position, Horizontal(curve.Tangent(t)));
                }
            }
            return null;
        }

        private Movement[] Movements(JunctionNativeInterface entry)
        {
            var results = new List<Movement>();
            var path = new List<int>(); var stations = new List<double>(); var active = new HashSet<int>();
            foreach (int first in entries.GetValueOrDefault(entry) ?? []) Walk(first, 0, double.PositiveInfinity);
            return results.ToArray();
            void Walk(int curve, double station, double firstConflict)
            {
                if (!active.Add(curve)) return;
                path.Add(curve); stations.Add(station);
                foreach (var hit in conflicts[curve]) firstConflict = Math.Min(firstConflict, Math.Max(0, station + hit.Position - hit.Radius));
                foreach (ulong exit in outlets[curve])
                {
                    int at = double.IsFinite(firstConflict) ? stations.FindLastIndex(s => s <= firstConflict) : -1;
                    float t = at < 0 ? 0 : (float)Math.Clamp((firstConflict - stations[at]) / curves[path[at]].Length, 0, 1);
                    results.Add(new(path.ToArray(), exit, stations.ToArray(), at, t));
                }
                if (!outlets.Contains(curve))
                    foreach (int next in curves[curve].Next) Walk(next, station + curves[curve].Length, firstConflict);
                path.RemoveAt(path.Count - 1); stations.RemoveAt(stations.Count - 1); active.Remove(curve);
            }
        }

        private double ConflictStation(Movement path) => path.Stations[path.ConflictIndex] + path.ConflictParameter * curves[path.Curves[path.ConflictIndex]].Length;
        private (int Index, float Parameter) Locate(Movement path, double station)
        {
            int i = Array.BinarySearch(path.Stations, station);
            if (i < 0) i = ~i - 1;
            return (i, (float)Math.Clamp((station - path.Stations[i]) / curves[path.Curves[i]].Length, 0, 1));
        }
        private static bool After(Sample a, Sample b) => a.Index > b.Index || a.Index == b.Index && a.Parameter > b.Parameter;
        private IComparer<int[]> CurveOrder() => Comparer<int[]>.Create((a, b) =>
        {
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                int part = keys[a[i]].Object.CompareTo(keys[b[i]].Object);
                if (part != 0) return part;
                int curve = keys[a[i]].Curve.CompareTo(keys[b[i]].Curve);
                if (curve != 0) return curve;
            }
            return a.Length.CompareTo(b.Length);
        });
    }

    internal static IEnumerable<float> PositiveIntersections(NativeLaneCurve curve, Vector3 point, Vector3 normal, float limit)
    {
        double from = Vector3.Dot(curve.Start - point, normal), to = Vector3.Dot(curve.End - point, normal);
        double first = Vector3.Dot(curve.StartTangent, normal), last = Vector3.Dot(curve.EndTangent, normal);
        double a = 2 * (from - to) + first + last, b = 3 * (to - from) - 2 * first - last;
        double Value(double t) => ((a * t + b) * t + first) * t + from;
        var cuts = new List<double> { 0, limit };
        void Add(double t) { if (t > 0 && t < limit) cuts.Add(t); }
        double discriminant = b * b - 3 * a * first;
        if (Math.Abs(a) < 1e-10) { if (Math.Abs(b) > 1e-10) Add(-first / (2 * b)); }
        else if (discriminant > 0)
        {
            double root = Math.Sqrt(discriminant);
            Add((-b - root) / (3 * a)); Add((-b + root) / (3 * a));
        }
        cuts.Sort();
        const double tolerance = .0001;
        if (Math.Abs(from) <= tolerance && first > tolerance) yield return 0;
        for (int i = 1; i < cuts.Count; i++)
        {
            double lo = cuts[i - 1], hi = cuts[i], loValue = Value(lo), hiValue = Value(hi);
            if (loValue >= -tolerance || hiValue < -tolerance || hiValue <= loValue) continue;
            for (int step = 0; step < 24; step++)
            {
                double mid = (lo + hi) / 2;
                if (Value(mid) < 0) lo = mid; else hi = mid;
            }
            float result = (float)((lo + hi) / 2);
            if (Vector3.Dot(curve.Tangent(result), normal) > tolerance) yield return result;
        }
    }

    internal static double HeadingSpread(IReadOnlyList<Vector2> headings)
    {
        double min = 1;
        for (int i = 0; i < headings.Count; i++)
            for (int j = i + 1; j < headings.Count; j++) min = Math.Min(min, Dot(headings[i], headings[j]));
        return Math.Acos(Math.Clamp(min, -1, 1)) * 180 / Math.PI;
    }

    private static HashSet<int> Reach(IEnumerable<int> initial, Func<int, IEnumerable<int>> next)
    {
        var result = new HashSet<int>(); var pending = new Stack<int>(initial);
        while (pending.TryPop(out var id))
            if (result.Add(id)) foreach (int nearby in next(id)) pending.Push(nearby);
        return result;
    }
    private static Vector3 Forward(Quaternion rotation) => Vector3.Transform(-Vector3.UnitZ, rotation);
    private static Vector2 Horizontal(Vector3 value)
    {
        var direction = new Vector2(value.X, value.Z);
        return direction.LengthSquared() > 1e-10f ? Vector2.Normalize(direction) : Vector2.Zero;
    }
    internal static double Dot(Vector2 a, Vector2 b)
    {
        double dot = (double)a.X * b.X + (double)a.Y * b.Y;
        double norm = Math.Sqrt(((double)a.X * a.X + (double)a.Y * a.Y) * ((double)b.X * b.X + (double)b.Y * b.Y));
        return norm == 0 ? -1 : dot / norm;
    }
    private static JunctionOfflineContractException Fail(string contract, string context, string details) => new(contract, context, details);
}
