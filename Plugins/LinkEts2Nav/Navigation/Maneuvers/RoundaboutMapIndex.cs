using System.Collections.ObjectModel;
using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

/// <summary>Persistent map annotations. Search memoization exists only inside BuildNewSectors.</summary>
public sealed class RoundaboutMapIndex
{
    private readonly SpecialRoundaboutCatalog special;
    private readonly Dictionary<ulong,SpecialRoundaboutPrefab> resources = [];
    private readonly HashSet<string> diagnostics = [];
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();
    public RoundaboutMapIndex(SpecialRoundaboutCatalog? special=null) => this.special=special??SpecialRoundaboutCatalog.Default;
    private readonly HashSet<SectorCoordinate> built = [];
    private readonly Dictionary<SectorCoordinate, HashSet<RoundaboutBoundaryDependency>> waitingBoundaries = [];
    private readonly HashSet<SectorCoordinate> dirtyAttachments = [];
    private readonly Dictionary<ulong, MapQueryResult<NativeLaneSeam?>> attachments = [];
    public IReadOnlyList<MapQueryIssue> MapIssues {get;private set;}=[];
    internal IReadOnlyDictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>> PendingComponents {get;private set;}
        = new Dictionary<ulong,IReadOnlyList<PendingRoundaboutBoundary>>();
    public IReadOnlyDictionary<SectorCoordinate, IReadOnlySet<ulong>> UnresolvedBoundaryNodes =>
        waitingBoundaries.ToDictionary(p => p.Key, p => (IReadOnlySet<ulong>)p.Value.Select(d=>d.NodeUid).ToHashSet());
    private readonly Dictionary<ulong, (SectorCoordinate Sector, RoundaboutCurve[] Curves, RoundaboutCurveKey[] Entrances,string Access)> prefabs = [];
    private readonly Dictionary<RoundaboutCurveKey, RoundaboutCurve> curves = [];
    private readonly Dictionary<string, RoundaboutStructure> structures = [];
    public IReadOnlyList<RoundaboutStructure> Structures => Array.AsReadOnly(structures.Values.ToArray());
    public IReadOnlyDictionary<ulong, RoundaboutStructure> RoadAnnotations => new ReadOnlyDictionary<ulong, RoundaboutStructure>(structures.Values
        .SelectMany(r => r.PrefabUids.Concat(r.Ring.Select(k => k.ItemUid)).Distinct().Select(uid => (uid, r)))
        .GroupBy(p => p.uid).ToDictionary(g => g.Key, g => g.First().r));
    public int BuiltSectorCount => built.Count;

    public void AddPrefab(Prefab prefab, PrefabDescriptor descriptor, string? resource=null,string access="native")
        => AddPrefab(prefab,descriptor,resource,access,null);

    internal void AddPrefab(Prefab prefab, PrefabPlayerProjection projection, string? resource=null)
        => AddPrefab(prefab,projection.Descriptor,resource,projection.CacheKey,projection.AllowedCurves);

    private void AddPrefab(Prefab prefab, PrefabDescriptor descriptor, string? resource,string access,
        IReadOnlyList<bool>? allowedCurves)
    {
        PrefabDescriptorInput.AssertCurveIndices(descriptor);
        if(prefabs.TryGetValue(prefab.Uid,out var previous)&&previous.Access==access)return;
        if(!PrefabPlacement.TryCreate(prefab,descriptor,out var placement))return;
        if(previous.Curves is not null)
        {
            // Additional permission evidence creates a new structural version.
            // Unchanged sectors still build once; invalidate only affected owners.
            var affected=structures.Values.Where(r=>r.PrefabUids.Contains(prefab.Uid)).ToArray();
            foreach(var structure in affected)
            {
                structures.Remove(structure.Id);
                foreach(ulong member in structure.PrefabUids)
                    if(prefabs.TryGetValue(member,out var owned))built.Remove(owned.Sector);
            }
            built.Remove(previous.Sector);
            foreach(var curve in previous.Curves)curves.Remove(curve.Key);
            string uid=prefab.Uid.ToString("X16");
            diagnostics.RemoveWhere(d=>d.Contains(uid,StringComparison.OrdinalIgnoreCase));
        }
        if(resource is not null)resources[prefab.Uid]=new(resource,descriptor.NavCurves.Count,descriptor.Nodes.Count);
        var entry = new Dictionary<int, ulong>(); var exit = new Dictionary<int, ulong>();
        var entryLanes = new Dictionary<int,int>(); var exitLanes=new Dictionary<int,int>();
        for (int n = 0; n < placement.ControlNodes.Count; n++)
        {
            foreach (int i in placement.ControlNodes[n].InputLines.Where(i => i != -1)) entry[i] = prefab.Nodes[n].Uid;
            foreach (int i in placement.ControlNodes[n].OutputLines.Where(i => i != -1)) exit[i] = prefab.Nodes[n].Uid;
            for(int lane=0;lane<placement.ControlNodes[n].InputLines.Length;lane++)entryLanes[placement.ControlNodes[n].InputLines[lane]]=lane;
            for(int lane=0;lane<placement.ControlNodes[n].OutputLines.Length;lane++)exitLanes[placement.ControlNodes[n].OutputLines[lane]]=lane;
        }
        var result = new List<RoundaboutCurve>();
        for (int i = 0; i < descriptor.NavCurves.Count; i++)
        {
            if (allowedCurves?[i] == false) continue;
            var curve = descriptor.NavCurves[i];
            var a = Vector3.Transform(-Vector3.UnitZ, curve.StartRotation) * curve.Length;
            var b = Vector3.Transform(-Vector3.UnitZ, curve.EndRotation) * curve.Length;
            int samples = Math.Max(4, (int)Math.Ceiling(curve.Length / 1.5));
            if (samples > 4096) continue;
            var points = PrefabPathGeometry.CurveGeometry(curve, placement, samples);
            result.Add(new(new(prefab.Uid, i), prefab.Uid, prefab.LeftHandTraffic, points,
                curve.NextLines.Select(j => new RoundaboutCurveKey(prefab.Uid, j)).ToArray(), entry.GetValueOrDefault(i), exit.GetValueOrDefault(i))
            {NativeCurve=Native(placement.ToWorld(curve.StartPosition),placement.ToWorld(curve.EndPosition),
                placement.ToWorldDirection(a),placement.ToWorldDirection(b)),EntryLane=entryLanes.GetValueOrDefault(i,-1),ExitLane=exitLanes.GetValueOrDefault(i,-1)});
        }
        var sector = TruckLib.ScsMap.Map.GetSectorOfCoordinate(prefab.Nodes[0].Position);
        prefabs[prefab.Uid] = (sector, result.ToArray(), entry.Keys.Select(i => new RoundaboutCurveKey(prefab.Uid, i)).ToArray(),access);
        foreach (var curve in result) curves[curve.Key] = curve;
        AttachmentsAdded(result.Select(c => c.EntryNode));
    }

    private static CubicPlaneCurve Native(Vector3 p,Vector3 q,Vector3 u,Vector3 v)
        => CubicPlaneCurve.Hermite(new(p.X,-(double)p.Z),new(q.X,-(double)q.Z),new(u.X,-(double)u.Z),new(v.X,-(double)v.Z));

    public void AddRoad(Road road,TrafficRuleDefinitionReader? definitions=null)
    {
        if (road.Node is not Node || road.ForwardNode is not Node || curves.ContainsKey(new(road.Uid, -1))) return;
        var (points,normals,reversePoints,reverseNormals)=SampleRoad(road);
        var native=Native(road.Node.Position,road.ForwardNode.Position,
            Vector3.Transform(new Vector3(0,0,-road.Length),road.Node.Rotation),
            Vector3.Transform(new Vector3(0,0,-road.Length),road.ForwardNode.Rotation));
        var traffic=definitions?.RoadTrafficDirections(road);
        // Road states describe road connectivity, not a claim about exact lane trajectories.
        curves[new(road.Uid, -1)] = new(new(road.Uid, -1), null, road.LeftHandTraffic, points, [], road.Node.Uid, road.ForwardNode.Uid)
            {NativeCurve=native,ProvenTraffic=traffic?.Forward==true,TrafficKnown=traffic?.Forward.HasValue==true,RoadNormals=normals};
        curves[new(road.Uid, -2)] = new(new(road.Uid, -2), null, road.LeftHandTraffic, reversePoints, [], road.ForwardNode.Uid, road.Node.Uid)
            {NativeCurve=native.Reverse(),ProvenTraffic=traffic?.Reverse==true,TrafficKnown=traffic?.Reverse.HasValue==true,
                RoadNormals=reverseNormals};
        AttachmentsAdded([road.Node.Uid, road.ForwardNode.Uid]);
    }

    internal static (IReadOnlyList<Vector3> Points,IReadOnlyList<Vector3> Normals,
        IReadOnlyList<Vector3> ReversePoints,IReadOnlyList<Vector3> ReverseNormals) SampleRoad(Road road)
    {
        int intervals=Math.Clamp((int)Math.Ceiling(road.Length/3),8,1024);
        var points = new UniformCurveGeometry(intervals, i => road.InterpolateCurve((float)i / intervals).Position);
        Vector3 Normal(int i)
            => Vector3.Normalize(Vector3.Transform(Vector3.UnitX, road.InterpolateCurve((float)i / intervals).Rotation));
        var normals = new UniformCurveGeometry(intervals, Normal);
        return (points, normals, new ReversedGeometry(points),
            new UniformCurveGeometry(intervals, i => -Normal(intervals - i)));
    }

    // Invalidate only searches that actually reached an attachment now supplied
    // by new geometry. Loading an unrelated sector does not repeat old searches.
    private void AttachmentsAdded(IEnumerable<ulong> nodes)
    {
        var added = nodes.Where(n => n != 0).ToHashSet();
        foreach (var pending in waitingBoundaries.ToArray())
            if (pending.Value.Any(d=>added.Contains(d.NodeUid)))
            {
                built.Remove(pending.Key);
                dirtyAttachments.Add(pending.Key);
            }
    }

    public void BuildNewSectors(IEnumerable<SectorCoordinate> sectors, CancellationToken token = default,
        Func<ulong,MapQueryIssue>? missingConnection=null)
        => BuildNewSectors(sectors, token, missingConnection, null);

    internal void BuildNewSectors(IEnumerable<SectorCoordinate> sectors, CancellationToken token,
        Func<ulong,MapQueryIssue>? missingConnection, NativeLaneSeamIndex? seams)
    {
        var oldPending=PendingComponents.Values.SelectMany(value=>value).Select(p=>p.NodeUid).ToHashSet();
        if (seams is not null)
            foreach (ulong node in curves.Values.Where(curve => curve.ExitNode != 0 && curve.PrefabUid.HasValue)
                .Select(curve => curve.ExitNode).Distinct().Where(seams.HasNode))
            {
                var result = seams.Get(node);
                if (!attachments.TryGetValue(node, out var prior) || !prior.IsSuccess)
                {
                    attachments[node] = result;
                    if (result.IsSuccess && prior.Issue is not null) AttachmentsAdded([node]);
                }
            }
        foreach(var (sector,dependencies) in waitingBoundaries)
            if(dependencies.Any(dependency=>oldPending.Contains(dependency.NodeUid)
                && Resolve(dependency.NodeUid) is not MissingMapObjects))
            {
                built.Remove(sector);
                dirtyAttachments.Add(sector);
            }
        // A completed attachment can dirty an older search cell outside the new
        // active window. Its native curves are already retained by this index.
        var fresh = sectors.Concat(dirtyAttachments)
            .Where(s => !built.Contains(s)).Distinct().ToArray();
        var inputs = curves.Values.Where(c => c.EntryNode != 0).ToLookup(c => c.EntryNode);
        var graph = curves.Values.ToDictionary(c => c.Key, c =>
        {
            if (c.ExitNode == 0) return c;
            var candidates = inputs[c.ExitNode].Where(n => n.Key.ItemUid != c.Key.ItemUid);
            if (c.PrefabUid is ulong owner && attachments.TryGetValue(c.ExitNode, out var attachment))
            {
                if (attachment.Value is { } seam && seam.Owns(owner))
                {
                    var paired = candidates.Where(n => n.PrefabUid is ulong other
                        && seam.Connects(owner, c.ExitLane, other, n.EntryLane)).Select(n => n.Key);
                    return c with { Next = c.Next.Concat(paired).Distinct().ToArray(),
                        UsesPrefabSeam = true, ClosedAttachment = true };
                }
                if (attachment.Issue is not null)
                    candidates = candidates.Where(n => n.PrefabUid is null);
            }
            var next = candidates.Select(n => n.Key);
            return c with { Next = c.Next.Concat(next).Distinct().ToArray() };
        });
        var classified=structures.Values.Where(r=>r.SpecialDefinitionId is not null).SelectMany(r=>r.PrefabUids).ToHashSet();
        foreach(var declared in special.Build(graph,resources,classified,message=>diagnostics.Add(message),token))
        {
            if(declared.DirectionCheck is { } check)diagnostics.Add($"Declared {declared.SpecialDefinitionId}: {check}");
            if(declared.LaneGeometry is { } geometry)diagnostics.Add($"Declared {declared.SpecialDefinitionId}: {geometry}");
            foreach(var automatic in structures.Values.Where(r=>r.SpecialDefinitionId is null
                &&r.PrefabUids.Intersect(declared.PrefabUids).Any()).Select(r=>r.Id).ToArray())structures.Remove(automatic);
            structures[declared.Id]=declared;
            classified.UnionWith(declared.PrefabUids);
        }
        classified.UnionWith(structures.Values.SelectMany(structure => structure.PrefabUids));
        var prefabsBySector = prefabs.ToLookup(prefab => prefab.Value.Sector);
        var curvesByOwner = graph.Values.ToLookup(curve => curve.Key.ItemUid);
        foreach (var sector in fresh)
        {
            token.ThrowIfCancellationRequested();
            // All dictionaries used to memoize this sector's search die with this builder.
            var builder = new RoundaboutBuilder(graph, curvesByOwner);
            var additions = new List<RoundaboutStructure>();
            var missing = new HashSet<RoundaboutBoundaryDependency>();
            foreach (var pair in prefabsBySector[sector].OrderBy(p => p.Key))
            {
                if (classified.Contains(pair.Key)) continue;
                var found = builder.Find(pair.Key, pair.Value.Entrances, token);
                if (found is not null)
                {
                    additions.Add(found);
                    classified.UnionWith(found.PrefabUids);
                }
                else missing.UnionWith(builder.BoundaryDependencies);
            }
            foreach(var check in builder.DirectionChecks)diagnostics.Add(check.ToString());
            foreach(var geometry in builder.GeometryChecks)diagnostics.Add(geometry.ToString());
            token.ThrowIfCancellationRequested();
            foreach (var found in additions) structures.TryAdd(found.Id, found);
            if (missing.Count == 0) waitingBoundaries.Remove(sector);
            else waitingBoundaries[sector] = missing;
            built.Add(sector);
            dirtyAttachments.Remove(sector);
        }
        var boundaryIssues = waitingBoundaries.Values.SelectMany(nodes=>nodes)
            .DistinctBy(p=>(p.Entrance,p.NodeUid))
            .Select(p=>(Boundary:p, Issue:(Resolve(p.NodeUid)
                ??new MapQueryFailure(MapQueryFailureKind.UnresolvedReference,$"Roundabout search interface {p.NodeUid:X16} has an unresolved external attachment and lacks evidence from its owning sector"))
                with{QueryAnchor=p.QueryAnchor}))
            .ToArray();
        MapIssues=boundaryIssues.Select(item=>item.Issue).ToArray();
        var members=RoadAnnotations.Keys.ToHashSet();
        var pending=boundaryIssues.Where(item=>item.Issue is MissingMapObjects)
            .SelectMany(item=>item.Boundary.Owners.Select(owner=>(Owner:owner,
                Boundary:new PendingRoundaboutBoundary(item.Boundary.NodeUid,(MissingMapObjects)item.Issue))));
        // A road at an unpublished joint may have no loaded prefab entrance
        // from which the roundabout search could reach it.
        var roadBoundaries=graph.Values.Where(curve=>curve.PrefabUid is null&&curve.Next.Count==0&&curve.ExitNode!=0
            &&!members.Contains(curve.Key.ItemUid))
            .Select(curve=>(Curve:curve,Issue:Resolve(curve.ExitNode))).Where(item=>item.Issue is MissingMapObjects)
            .Select(item=>(Owner:item.Curve.Key.ItemUid,
                Boundary:new PendingRoundaboutBoundary(item.Curve.ExitNode,(MissingMapObjects)item.Issue!)));
        PendingComponents=pending.Concat(roadBoundaries).Where(item=>!members.Contains(item.Owner))
            .GroupBy(item=>item.Owner).ToDictionary(g=>g.Key,g=>(IReadOnlyList<PendingRoundaboutBoundary>)
                g.Select(item=>item.Boundary).DistinctBy(boundary=>boundary.NodeUid).OrderBy(boundary=>boundary.NodeUid).ToArray());

        MapQueryIssue? Resolve(ulong node)=>attachments.GetValueOrDefault(node).Issue??missingConnection?.Invoke(node);
    }
}
