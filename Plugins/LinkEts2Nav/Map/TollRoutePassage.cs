using System.Numerics;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

/// <summary>The native paths between the two ordered SDK ports of one toll facility visit.</summary>
internal sealed class TollRoutePassage
{
    private sealed record Curve(int Index, LanePolyline Line, Vector3 Minimum, Vector3 Maximum);
    private const float LaneToleranceMeters = 2;
    private const float BarrierSideToleranceMeters = 6;
    private static readonly DirectedPathMatcher matcher = new(horizontalToleranceMeters: LaneToleranceMeters);
    private readonly IReadOnlyList<Curve> curves;
    private readonly IReadOnlyDictionary<int, double> mandatoryDistances;
    public ulong PrefabUid { get; }
    public double? FromEntryMeters { get; }

    private TollRoutePassage(ulong prefabUid, IReadOnlyList<Curve> curves,
        IReadOnlyDictionary<int, double> mandatoryDistances, double? fromEntryMeters)
    {
        PrefabUid = prefabUid;
        this.curves = curves;
        this.mandatoryDistances = mandatoryDistances;
        FromEntryMeters = fromEntryMeters;
    }

    public static TollRoutePassage? Build(DirectedRoad edge, TollGateMap gates)
    {
        var geometry = edge.LanePaths.FirstOrDefault()?.NativeGeometry;
        if (geometry is null) return null;
        var gateCurves = gates.ForPrefab(geometry.PrefabUid).ToLookup(gate => gate.CurveIndex);
        if (gateCurves.Count == 0) return null;
        var curves = geometry.Curves.ToDictionary(curve => curve.Index);
        var entries = geometry.Inputs.Where(port => port.NodeUid == edge.StartNodeUid).Select(port => port.CurveIndex).Distinct().ToArray();
        var exits = geometry.Outputs.Where(port => port.NodeUid == edge.EndNodeUid).Select(port => port.CurveIndex).ToHashSet();
        if (entries.Length == 0 || exits.Count == 0 || entries.Concat(exits).Any(index => !curves.ContainsKey(index))
            || curves.Values.Any(curve => curve.Next.Any(next => !curves.ContainsKey(next))))
            return null;

        // Other exits are terminal and cannot be used to prove any continuation on this SDK visit.
        var ports = geometry.Outputs.Select(port => port.CurveIndex).ToHashSet();
        IEnumerable<int> Next(int index) => ports.Contains(index) ? [] : curves[index].Next;
        var previous = curves.Keys.SelectMany(index => Next(index).Select(next => (Next: next, Previous: index)))
            .ToLookup(pair => pair.Next, pair => pair.Previous);
        var toExit = Reach(exits, index => previous[index]);
        var liveEntries = entries.Where(toExit.Contains).ToArray();
        var live = Reach(liveEntries, index => Next(index).Where(toExit.Contains));
        if (!exits.Overlaps(live) || live.Any(index => curves[index].MapIssue is not null)) return null;

        var lines = curves.Values.Select(curve =>
        {
            var count = Math.Clamp((int)Math.Ceiling(Math.Max(Vector3.Distance(curve.Start, curve.End),
                Math.Max(curve.StartTangent.Length(), curve.EndTangent.Length())) / 2), 4, 128);
            var line = new LanePolyline(Enumerable.Range(0, count + 1).Select(i => curve.Position((float)i / count)));
            return new Curve(curve.Index, line, line.Points.Aggregate(Vector3.Min), line.Points.Aggregate(Vector3.Max));
        }).ToDictionary(curve => curve.Index);
        var distances = new Dictionary<int, double>();
        var queue = new PriorityQueue<int, double>();
        foreach (int index in live)
        {
            var line = lines[index].Line;
            if (!double.IsFinite(line.Length) || line.Length <= 0) return null;
            var stations = gateCurves[index].Select(gate => (gate.Position, Projection: line.Project(gate.Position)))
                .Where(point => point.Projection.Error <= BarrierSideToleranceMeters
                    && Math.Abs(line.At(point.Projection.Along).Y - point.Position.Y) <= 3)
                .Select(point => point.Projection.Along).ToArray();
            if (stations.Length == 0) continue;
            distances.Add(index, stations.Min());
            queue.Enqueue(index, stations.Min());
        }
        if (distances.Count == 0) return null;

        var gateIndices = distances.Keys.ToHashSet();
        var bypass = Reach(exits.Where(index => !gateIndices.Contains(index)),
            index => previous[index].Where(before => live.Contains(before) && !gateIndices.Contains(before)));
        while (queue.TryDequeue(out int index, out double distance))
        {
            if (distance != distances[index]) continue;
            foreach (int before in previous[index].Where(live.Contains))
            {
                if (gateIndices.Contains(before)) continue;
                double candidate = distance + lines[before].Line.Length;
                if (candidate >= distances.GetValueOrDefault(before, double.PositiveInfinity)) continue;
                distances[before] = candidate;
                queue.Enqueue(before, candidate);
            }
        }
        foreach (int index in bypass) distances.Remove(index);
        double? entryDistance = liveEntries.All(distances.ContainsKey) ? liveEntries.Min(index => distances[index]) : null;
        return new(geometry.PrefabUid, lines.Values.ToArray(), distances, entryDistance);
    }

    // Curves to a different outlet are rivals for position matching, even though they cannot
    // make a bypass legal. Shared curves remain candidates until there is physical separation.
    public double? FromPosition(Vector3 position, Vector3 heading)
    {
        var fits = new List<(int Index, double Error, double Along)>();
        foreach (var curve in curves)
        {
            if (position.X < curve.Minimum.X - LaneToleranceMeters || position.X > curve.Maximum.X + LaneToleranceMeters
                || position.Z < curve.Minimum.Z - LaneToleranceMeters || position.Z > curve.Maximum.Z + LaneToleranceMeters)
                continue;
            if (matcher.ProjectPolyline(position, heading, curve.Line.Points) is {} fit)
                fits.Add((curve.Index, fit.Error, curve.Line.Project(fit.Position).Along));
        }
        if (fits.Count == 0) return null;
        double nearest = fits.Min(fit => fit.Error);
        double distance = double.PositiveInfinity;
        foreach (var fit in fits.Where(fit => fit.Error <= nearest + PrefabLanePositionIndex.LaneSeparation))
        {
            if (!mandatoryDistances.TryGetValue(fit.Index, out double start) || start <= fit.Along)
                return null;
            distance = Math.Min(distance, start - fit.Along);
        }
        return distance;
    }

    private static HashSet<int> Reach(IEnumerable<int> starts, Func<int, IEnumerable<int>> next)
    {
        var reached = new HashSet<int>();
        var pending = new Stack<int>(starts);
        while (pending.TryPop(out int index))
            if (reached.Add(index))
                foreach (int neighbour in next(index)) pending.Push(neighbour);
        return reached;
    }
}
