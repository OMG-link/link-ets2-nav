using System.Numerics;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

public sealed record RoundaboutCurveKey(ulong ItemUid, int CurveIndex);
internal sealed record RoundaboutBoundaryDependency(ulong NodeUid,RoundaboutCurveKey Entrance,Vector3 QueryAnchor,
    IReadOnlyList<ulong> Owners);
public sealed record RoundaboutExit(ulong NodeUid, IReadOnlyList<RoundaboutCurveKey> Branches);
public sealed record RoundaboutStructure(string Id, IReadOnlyList<ulong> PrefabUids,
    IReadOnlyList<RoundaboutCurveKey> Ring, IReadOnlyList<Vector3> Geometry,
    double Circularity, IReadOnlyList<RoundaboutExit> Exits)
{
    private readonly IReadOnlyList<Vector3> suppliedGeometry = Geometry;
    internal IReadOnlyDictionary<RoundaboutCurveKey, RoundaboutCurve>? RingCurves { get; init; }
    public IReadOnlyList<Vector3> Geometry => RingCurves is { } curves
        ? RoundaboutLaneGeometry.Build(curves, Ring).Points : suppliedGeometry;

    public IReadOnlyList<RoundaboutEntryPort> EntryPorts { get; init; } = [];
    public IReadOnlyList<RoundaboutExitPort> ExitPorts { get; init; } = [];
    public RoundaboutBearingFrame? BearingFrame { get; init; }
    public IReadOnlySet<ulong> InternalNodes { get; init; } = new HashSet<ulong>();
    public double RingLength { get; init; }
    public string? SpecialDefinitionId { get; init; }
    public RoundaboutDirectionResult? DirectionCheck { get; init; }
    public RoundaboutLaneGeometryInfo? LaneGeometry { get; init; }
}

/// <summary>Actual directed PPD curves; road links are explicitly distinguished from prefab curves.</summary>
public sealed record RoundaboutCurve(RoundaboutCurveKey Key, ulong? PrefabUid,
    bool LeftHandTraffic, IReadOnlyList<Vector3> Points, IReadOnlyList<RoundaboutCurveKey> Next,
    ulong EntryNode = 0, ulong ExitNode = 0)
{
    public CubicPlaneCurve? NativeCurve { get; init; }
    // Unknown road traffic is not proof of a legal directed walk.
    public bool ProvenTraffic { get; init; } = true;
    public bool TrafficKnown { get; init; } = true;
    public int EntryLane { get; init; } = -1;
    public int ExitLane { get; init; } = -1;
    internal bool UsesPrefabSeam { get; init; }
    internal bool ClosedAttachment { get; init; }
    /// <summary>Upstream Road.InterpolateCurve lateral basis at the same uniform parameters as Points.</summary>
    public IReadOnlyList<Vector3>? RoadNormals { get; init; }
}

/// <summary>One short-lived search session per newly constructed sector. Does not own map objects.</summary>
public sealed class RoundaboutBuilder
{
    internal const int MaximumPrefabs = 10;
    // Initial threshold separates the two verified rings from a nearby road-block loop (Q=.805).
    internal const double MinimumCircularity = .85;
    private readonly Dictionary<RoundaboutCurveKey, RoundaboutCurve> graph;
    private readonly ILookup<ulong, RoundaboutCurve>? curvesByOwner;
    public List<RoundaboutDirectionResult> DirectionChecks { get; } = [];
    public List<RoundaboutLaneGeometryInfo> GeometryChecks { get; } = [];
    // Only boundary attachment gaps can be completed by another map object.
    // Missing indices inside an already-read PPD are not missing sectors.
    public IReadOnlySet<ulong> UnresolvedBoundaryNodes => unresolvedBoundaryNodes;
    private readonly HashSet<ulong> unresolvedBoundaryNodes = [];
    internal IReadOnlyList<RoundaboutBoundaryDependency> BoundaryDependencies=>boundaryDependencies;
    private readonly List<RoundaboutBoundaryDependency> boundaryDependencies=[];
    // Session-only memo 1: deterministic branch choice, including unresolved branches.
    private readonly Dictionary<RoundaboutCurveKey, RoundaboutCurveKey?> successors = new();
    // Session-only memo 2: resolved suffix and ALL owners traversed to reach it.
    // Range-limit and incomplete-data failures are not entered here.
    private readonly Dictionary<RoundaboutCurveKey, (RoundaboutCurveKey[] Ring, ulong[] Owners)> completed = new();

    public RoundaboutBuilder(IEnumerable<RoundaboutCurve> curves)
        : this(curves.ToDictionary(c => c.Key)) { }

    internal RoundaboutBuilder(Dictionary<RoundaboutCurveKey, RoundaboutCurve> graph,
        ILookup<ulong, RoundaboutCurve>? curvesByOwner = null)
    {
        this.graph = graph;
        this.curvesByOwner = curvesByOwner;
    }

    private IReadOnlyDictionary<RoundaboutCurveKey, RoundaboutCurve> RingOwners(IReadOnlyList<RoundaboutCurveKey> ring)
        => curvesByOwner is null ? graph : ring.Select(key => key.ItemUid).Distinct()
            .SelectMany(owner => curvesByOwner[owner]).ToDictionary(curve => curve.Key);

    public RoundaboutStructure? Find(ulong initialPrefab, IEnumerable<RoundaboutCurveKey> entrances,
        CancellationToken cancellationToken = default)
    {
        unresolvedBoundaryNodes.Clear();
        boundaryDependencies.Clear();
        foreach (var entrance in entrances.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ring = Walk(entrance, cancellationToken);
            if (ring.Length == 0 || !ring.Any(k => graph[k].PrefabUid == initialPrefab)) continue;
            var laneGeometry=RoundaboutLaneGeometry.Build(graph,ring);
            GeometryChecks.Add(laneGeometry.Info);
            var points = laneGeometry.Points;
            double quality = Circularity(points);
            if (quality < MinimumCircularity) continue;
            var check=RoundaboutDirection.Check(RingOwners(ring),ring,cancellationToken);
            DirectionChecks.Add(check);
            if(check.OppositeWalk)continue;
            var members = ring.Select(k => graph[k].PrefabUid).OfType<ulong>().Distinct().Order().ToArray();
            var structure = Assemble(ring, members, quality, cancellationToken);
            if (structure is not null) return structure with{DirectionCheck=check,LaneGeometry=laneGeometry.Info};
        }
        return null;
    }

    /// <summary>Explicit database reference order; it need not be a native drivable cycle.</summary>
    public RoundaboutStructure? BuildDeclaredCircuit(IReadOnlyList<RoundaboutCurveKey> reference,
        CancellationToken token=default)
    {
        if(reference.Count==0||reference.Any(k=>!graph.ContainsKey(k)))return null;
        var ring=reference.ToArray();
        var members=ring.Select(k=>graph[k].PrefabUid).OfType<ulong>().Distinct().Order().ToArray();
        if(members.Length==0)return null;
        var laneGeometry=RoundaboutLaneGeometry.Build(graph,ring);GeometryChecks.Add(laneGeometry.Info);
        var points=laneGeometry.Points;
        var check=RoundaboutDirection.Check(graph,ring,token);DirectionChecks.Add(check);
        // Explicit reviewed declarations retain authority; expose any contradiction
        // rather than silently changing the user-maintained exception database.
        var assembled=Assemble(ring,members,Circularity(points),token);
        return assembled is null?null:assembled with {DirectionCheck=check,LaneGeometry=laneGeometry.Info};
    }

    private RoundaboutStructure? Assemble(RoundaboutCurveKey[] ring, ulong[] members,
        double quality, CancellationToken token)
    {
        // Multiple lane rings of the same prefab set identify one physical roundabout.
        var id = string.Join("/", members.Select(uid => $"{uid:X16}"));
        var ports = RoundaboutPorts.Build(RingOwners(ring), ring, members, token);
        var exits = ports.Exits.Select(p => new RoundaboutExit(p.BoundaryNodeUid, p.Branches)).ToArray();
        return new(id, members, ring, [], quality, exits)
        { RingCurves=ring.ToDictionary(key => key, key => graph[key]), EntryPorts=ports.Entries, ExitPorts=ports.Exits, RingLength=ports.Length,
          BearingFrame=ports.Frame,InternalNodes=ports.InternalNodes };
    }

    private RoundaboutCurveKey[] Walk(RoundaboutCurveKey start, CancellationToken token)
    {
        var path = new List<RoundaboutCurveKey>();
        var seen = new Dictionary<RoundaboutCurveKey, int>();
        var prefabs = new HashSet<ulong>();
        var current = start;
        RoundaboutCurveKey[] ring = [];
        bool cacheable = false;
        ulong[] cachedTailOwners = [];
        while (graph.TryGetValue(current, out var curve))
        {
            token.ThrowIfCancellationRequested();
            if (seen.TryGetValue(current, out int index))
            { ring = path.Skip(index).ToArray(); cacheable = true; break; }
            if (completed.TryGetValue(current, out var cached))
            {
                var total = prefabs.Concat(cached.Owners).Distinct().Count();
                if (total <= MaximumPrefabs) { ring = cached.Ring; cachedTailOwners = cached.Owners; cacheable = true; }
                break;
            }
            if (curve.PrefabUid is { } owner && !prefabs.Contains(owner))
            { if (prefabs.Count == MaximumPrefabs) break; prefabs.Add(owner); }
            seen[current] = path.Count; path.Add(current);
            if (!successors.TryGetValue(current, out var next))
                successors[current] = next = Choose(curve);
            if (next is null)
            {
                if (curve.Next.Count == 0 && curve.ExitNode != 0 && !curve.ClosedAttachment)
                {
                    unresolvedBoundaryNodes.Add(curve.ExitNode);
                    if(graph.TryGetValue(start,out var entrance)&&entrance.Points.Count>0)
                        boundaryDependencies.Add(new(curve.ExitNode,start,entrance.Points[0],
                            path.Select(key=>key.ItemUid).Distinct().ToArray()));
                }
                // A missing referenced curve is incomplete map data, not a permanent dead end.
                cacheable = curve.Next.All(graph.ContainsKey)
                    && !(curve.Next.Count == 0 && curve.ExitNode != 0 && !curve.ClosedAttachment); break;
            }
            current = next;
        }
        // Preserve every owner in the cached suffix, not just owners on the final ring.
        // Otherwise reusing a result could accidentally bypass the ten-prefab limit.
        if (cacheable)
        {
            var suffixOwners = cachedTailOwners.Concat(ring.Select(k => graph[k].PrefabUid).OfType<ulong>()).ToHashSet();
            for (int i = path.Count - 1; i >= 0; i--)
            {
                if (graph[path[i]].PrefabUid is { } owner) suffixOwners.Add(owner);
                completed[path[i]] = (ring, suffixOwners.ToArray());
            }
        }
        return ring;
    }

    private RoundaboutCurveKey? Choose(RoundaboutCurve current)
    {
        // Never choose from a partial branch set: a missing branch might be the innermost one.
        if (current.Next.Count == 0 || current.Next.Any(k => !graph.ContainsKey(k))) return null;
        var candidates = current.Next.Select(k => graph[k]).ToArray();
        if (candidates.Length == 1) return candidates[0].Key;
        var tangent = Direction(current.Points, false);
        if(current.ExitNode!=0 && candidates[0].PrefabUid is {} nextPrefab && current.PrefabUid!=nextPrefab
            && candidates.All(c=>c.PrefabUid==nextPrefab&&c.EntryNode==current.ExitNode&&c.EntryLane>=0))
        {
            var end=current.Points[^1];
            var heading=Vector3.Normalize(tangent);
            bool Parallel(RoundaboutCurve c)=>Vector3.Dot(heading,Vector3.Normalize(Direction(c.Points,true)))>=.98f;
            if(!current.UsesPrefabSeam && current.PrefabUid.HasValue&&current.ExitLane>=0)
            {
                // Adjacent prefab ports share a control node across every lane. Only
                // a physical seam continues this lane, even if the next PPD renumbers it.
                candidates=candidates.Where(c=>Parallel(c)&&Vector3.Distance(end,c.Points[0])<=LaneRouteConnections.NativeSeamMeters).ToArray();
                if(candidates.Length==0)return null;
                if(candidates.Length==1)return candidates[0].Key;
            }
            else if(current.PrefabUid is null && current.RoadNormals is {Count:>0} normals)
            {
                // An ordinary road supplies a reference line. Its innermost parallel
                // entrance is determined by lateral position at the native cross-section.
                var normal=normals[^1];
                bool OnCrossSection(RoundaboutCurve c)
                {
                    var offset=c.Points[0]-end;
                    return (offset-normal*Vector3.Dot(normal,offset)).Length()<=LaneRouteConnections.NativeSeamMeters;
                }
                if(candidates.All(c=>Parallel(c)&&OnCrossSection(c)))
                {
                    var side=new Vector3(-heading.Z,0,heading.X)*(current.LeftHandTraffic?-1:1);
                    var ordered=candidates.Select(c=>(c.Key,Side:Vector3.Dot(c.Points[0]-end,side))).OrderBy(c=>c.Side).ToArray();
                    if(ordered[1].Side-ordered[0].Side>LaneRouteConnections.NativeSeamMeters)return ordered[0].Key;
                }
            }
        }
        var samples = candidates.Select(candidate => (candidate.Key, Points: SampledGeometry.Expand(candidate.Points))).ToArray();
        double distance = Math.Min(3, samples.Min(c => Length(c.Points)) * .2);
        return samples.Select(c => (c.Key, Angle: Angle(tangent, Ahead(c.Points, distance) - c.Points[0])))
            .OrderBy(c => current.LeftHandTraffic ? -c.Angle : c.Angle)
            .ThenBy(c => c.Key.ItemUid).ThenBy(c => c.Key.CurveIndex).First().Key;
    }

    private static double Length(IReadOnlyList<Vector3> points)
        => points.Zip(points.Skip(1)).Sum(p => (double)Vector3.Distance(p.First, p.Second));
    private static Vector3 Direction(IReadOnlyList<Vector3> points, bool start)
        => start ? points[1] - points[0] : points[^1] - points[^2];
    private static Vector3 Ahead(IReadOnlyList<Vector3> points, double distance)
    {
        for (int i = 1; i < points.Count; i++)
        { double length = Vector3.Distance(points[i - 1], points[i]); if (length >= distance && length > 0) return Vector3.Lerp(points[i - 1], points[i], (float)(distance / length)); distance -= length; }
        return points[^1];
    }
    private static double Angle(Vector3 a, Vector3 b) => Math.Atan2(a.X * b.Z - a.Z * b.X, a.X * b.X + a.Z * b.Z);
    public static double Circularity(IReadOnlyList<Vector3> points)
    {
        if (points.Count < 3) return 0;
        double area = 0, perimeter = 0; var origin = points[0];
        for (int i = 0; i < points.Count; i++)
        {
            var a = points[i] - origin; var b = points[(i + 1) % points.Count] - origin;
            area += (double)a.X * b.Z - (double)b.X * a.Z;
            perimeter += Math.Sqrt((double)(a.X - b.X) * (a.X - b.X) + (double)(a.Z - b.Z) * (a.Z - b.Z));
        }
        return perimeter > 0 ? 2 * Math.PI * Math.Abs(area) / (perimeter * perimeter) : 0;
    }
}
