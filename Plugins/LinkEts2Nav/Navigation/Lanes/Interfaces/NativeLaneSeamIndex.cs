using System.Collections.Concurrent;
using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal readonly record struct PrefabSeamPort(int Slot, int Curve, Vector3 Position);
internal sealed record NativeLaneSide(ulong Prefab, IReadOnlyList<PrefabSeamPort> Inputs, IReadOnlyList<PrefabSeamPort> Outputs);
internal readonly record struct NativeLanePair(ulong From, int ExitSlot, ulong To, int EntrySlot);
internal sealed record NativeLaneSeam(ulong Node, NativeLaneSide First, NativeLaneSide Second, IReadOnlyList<NativeLanePair> Pairs)
{
    internal bool Connects(ulong from, int exit, ulong to, int entry)
        => Pairs.Contains(new NativeLanePair(from, exit, to, entry));

    internal bool Owns(ulong prefab) => prefab == First.Prefab || prefab == Second.Prefab;
}

/// <summary>Native interfaces belong to a map window. Completed pairings can be reused by subsequent windows.</summary>
internal sealed class NativeLaneSeamIndex(TruckLib.ScsMap.Map window, Func<Prefab, PrefabDescriptor> descriptor,
    ConcurrentDictionary<ulong, NativeLaneSeam>? completed = null)
{
    private readonly ConcurrentDictionary<ulong, Lazy<MapQueryResult<NativeLaneSeam?>>> queries = new();
    private readonly ConcurrentDictionary<ulong, NativeLaneSeam> paired = completed ?? new();
    internal const float MatchMeters = 0.55f;
    internal const double MinimumSpacingMeters = 1.11;

    internal MapQueryResult<NativeLaneSeam?> Get(ulong uid)
        => queries.GetOrAdd(uid, node => new(() => Read(node))).Value;

    internal bool HasNode(ulong uid) => window.Nodes.TryGetValue(uid, out var node) && node is Node;

    internal IEnumerable<MissingMapObjects> Prepare(IEnumerable<Prefab> prefabs, CancellationToken token)
    {
        foreach (ulong node in prefabs.SelectMany(p => p.Nodes).Where(n => n is not null).Select(n => n.Uid).Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (Get(node).Issue is MissingMapObjects missing) yield return missing;
        }
    }

    private MapQueryResult<NativeLaneSeam?> Read(ulong uid)
    {
        if (!window.Nodes.TryGetValue(uid, out var raw) || raw is not Node node)
            return Missing([new(MapObjectKind.Node, uid)]);
        var (first, second) = NativeNodeConnections.DistinctReferences(node);
        if (first is not ulong a || second is not ulong b) return MapQueryResult<NativeLaneSeam?>.Ready(null);
        var left = window.MapItems.GetValueOrDefault(a);
        var right = window.MapItems.GetValueOrDefault(b);
        if ((left is not null && left is not Prefab) || (right is not null && right is not Prefab))
            return MapQueryResult<NativeLaneSeam?>.Ready(null);
        if (left is not Prefab lhs || right is not Prefab rhs)
            return Missing(new[] { (a, left), (b, right) }.Where(p => p.Item2 is null).Select(p => new MapObjectKey(MapObjectKind.Item, p.Item1)), node);
        var endpoints = lhs.Nodes.Concat(rhs.Nodes).Where(n => n is not Node).Select(n => new MapObjectKey(MapObjectKind.Node, n.Uid)).ToArray();
        if (endpoints.Length != 0) return Missing(endpoints, node);
        if (paired.TryGetValue(uid, out var seam)) return MapQueryResult<NativeLaneSeam?>.Ready(seam);
        var match = Match(uid, Ports(lhs, descriptor(lhs), uid), Ports(rhs, descriptor(rhs), uid));
        paired.TryAdd(uid, match);
        return MapQueryResult<NativeLaneSeam?>.Ready(match);

        MapQueryResult<NativeLaneSeam?> Missing(IEnumerable<MapObjectKey> keys, Node? anchor = null)
            => MapQueryResult<NativeLaneSeam?>.Unavailable(new MissingMapObjects(keys, $"Prefab lane interfaces at node {uid:X16} need native map objects.")
                { QueryAnchor = anchor?.Position });
    }

    internal static NativeLaneSide Ports(Prefab prefab, PrefabDescriptor descriptor, ulong uid)
    {
        PrefabPlacement.TryCreate(prefab, descriptor, out var placement);
        var indices = Enumerable.Range(0, prefab.Nodes.Count).Where(index => prefab.Nodes[index].Uid == uid).ToArray();
        if (indices.Length != 1)
            throw new NavigationContractException($"Prefab {prefab.Uid:X16}, shared node {uid:X16}: expected one native control interface, found {indices.Length}.");
        int control = indices[0];
        var native = placement.ControlNodes[control];
        var height = new Vector3(0, placement.ControlHeightAdjustment(control, prefab.Nodes[control].Position), 0);
        return new(prefab.Uid, Ports(native.InputLines, false), Ports(native.OutputLines, true));

        PrefabSeamPort[] Ports(IReadOnlyList<int> slots, bool output)
            => slots.Select((curve, slot) => (curve, slot)).Where(port => port.curve >= 0)
                .Select(port => new PrefabSeamPort(port.slot, port.curve, placement.ToWorld(output
                    ? descriptor.NavCurves[port.curve].EndPosition : descriptor.NavCurves[port.curve].StartPosition) + height)).ToArray();
    }

    internal static NativeLaneSeam Match(ulong node, NativeLaneSide first, NativeLaneSide second)
    {
        var pairs = new List<NativeLanePair>();
        MatchDirection(first, second);
        MatchDirection(second, first);
        return new(node, first, second, pairs.AsReadOnly());

        void MatchDirection(NativeLaneSide from, NativeLaneSide to)
        {
            var used = new HashSet<int>();
            foreach (var output in from.Outputs)
            {
                var candidates = to.Inputs.Where(input => GapSquared(output.Position, input.Position) <= (double)MatchMeters * MatchMeters).ToArray();
                if (candidates.Length == 0) continue;
                if (candidates.Length > 1 || !used.Add(candidates[0].Slot))
                    throw new NavigationContractException($"Shared node {node:X16}, prefabs {from.Prefab:X16} -> {to.Prefab:X16}: ambiguous lane interfaces. "
                        + $"Outputs [{Format(from.Outputs)}], inputs [{Format(to.Inputs)}].");
                pairs.Add(new(from.Prefab, output.Slot, to.Prefab, candidates[0].Slot));
            }
        }

        static string Format(IReadOnlyList<PrefabSeamPort> ports)
            => string.Join(", ", ports.Select(p => $"slot {p.Slot}, curve {p.Curve}, position {p.Position}"));
    }

    // Subtract in double precision; world positions are the same floats used by other PPD queries.
    internal static double GapSquared(Vector3 a, Vector3 b)
    {
        double x = (double)a.X - b.X, y = (double)a.Y - b.Y, z = (double)a.Z - b.Z;
        return x * x + y * y + z * z;
    }
}
