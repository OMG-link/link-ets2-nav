using System.Numerics;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.Map;

internal readonly record struct LimitEdgeKey(string Id,ulong Start,ulong End)
{
    public static LimitEdgeKey Of(RouteEdge road)=>new(road.Id,road.StartNodeUid,road.EndNodeUid);
}

/// <summary>A sign projected onto one directed road/PPD connection, not a propagated speed interval.</summary>
public sealed record ProjectedLimitSign(string SignId,double AlongMeters,Vector3 Position,LimitAction Action)
{
    internal (int Segment, double Fraction)? RoadSample { get; init; }
}

internal sealed class DirectedSignEvents(IReadOnlyList<PrefabLanePath> lanes, bool matchNativeLane = false)
{
    private readonly List<ProjectedLimitSign> passage=[];
    private Dictionary<PrefabLanePath,List<ProjectedLimitSign>>? byLane;

    private RouteEdge? routeReference;
    internal RouteEdge? RouteReference => routeReference;

    internal void UseRouteReference(RouteEdge reference, PrefabLanePath? shortest = null)
    {
        routeReference = reference;
        if (shortest is null || byLane is null) return;
        var common = new HashSet<string>(On(shortest).Select(sign => sign.SignId), StringComparer.Ordinal);
        foreach (var lane in lanes)
            common.IntersectWith(On(lane).Select(sign => sign.SignId));
        passage.AddRange(On(shortest).Where(sign => common.Contains(sign.SignId)));
    }

    public void Add(ProjectedLimitSign sign,PrefabLanePath? lane=null)
    {
        if(lane is null){passage.Add(sign);return;}
        byLane??=new(ReferenceEqualityComparer.Instance);
        if(!byLane.TryGetValue(lane,out var signs))byLane[lane]=signs=[];
        signs.Add(sign);
    }
    public void Sort()
    {
        static int Compare(ProjectedLimitSign a,ProjectedLimitSign b)=>a.AlongMeters!=b.AlongMeters
            ?a.AlongMeters.CompareTo(b.AlongMeters):StringComparer.Ordinal.Compare(a.SignId,b.SignId);
        passage.Sort(Compare);
        if(byLane is not null)foreach(var signs in byLane.Values)signs.Sort(Compare);
    }
    internal IReadOnlyList<ProjectedLimitSign> OnSlots(int entrance, int exit)
        => lanes.SingleOrDefault(lane => lane.EntryLane == entrance && lane.ExitLane == exit) is { } path ? On(path) : [];

    public bool Contains(PrefabLanePath? lane) => lane is null || Resolve(lane) is not null;
    public IReadOnlyList<ProjectedLimitSign> On(PrefabLanePath? lane)
        => lane is null ? passage : byLane is not null && Resolve(lane) is {} native ? byLane.GetValueOrDefault(native) ?? [] : [];

    private PrefabLanePath? Resolve(PrefabLanePath lane)
    {
        if (lanes.Contains(lane, ReferenceEqualityComparer.Instance)) return lane;
        if (!matchNativeLane) return null;
        return lanes.SingleOrDefault(candidate => candidate.PrefabUid == lane.PrefabUid
            && candidate.EntryNodeUid == lane.EntryNodeUid && candidate.ExitNodeUid == lane.ExitNodeUid
            && candidate.EntryLane == lane.EntryLane && candidate.ExitLane == lane.ExitLane
            && candidate.CurveIndices.SequenceEqual(lane.CurveIndices));
    }
}

public sealed class ProjectedSignIndex
{
    private readonly IReadOnlyDictionary<LimitEdgeKey,DirectedSignEvents> events;
    private readonly IReadOnlyDictionary<LimitEdgeKey,RoadSpeedContext?> metadata;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<RouteEdge, IReadOnlyList<ProjectedLimitSign>> sharedEvents = new();
    internal ProjectedSignIndex(IReadOnlyDictionary<LimitEdgeKey,DirectedSignEvents> events,
        IReadOnlyDictionary<LimitEdgeKey,RoadSpeedContext?> metadata, bool fixedStations = false)
    {
        this.events = events;
        this.metadata = metadata;
        FixedStations = fixedStations;
    }

    internal bool FixedStations { get; }

    public IReadOnlyList<ProjectedLimitSign> OnLane(RouteEdge passage, int entranceSlot, int exitSlot)
        => events.GetValueOrDefault(LimitEdgeKey.Of(passage))?.OnSlots(entranceSlot, exitSlot) ?? [];
    public IReadOnlyList<ProjectedLimitSign> On(RouteEdge road)
    {
        var edge = events.GetValueOrDefault(LimitEdgeKey.Of(road));
        return edge?.On(edge.RouteReference is null ? road.ObservedLane : null) ?? [];
    }

    internal bool TryReference(RouteEdge road, out RouteEdge reference)
    {
        var prepared = events.GetValueOrDefault(LimitEdgeKey.Of(road))?.RouteReference;
        reference = prepared ?? road;
        return prepared is not null;
    }
    internal RouteEdge ReferenceOrOriginal(RouteEdge road) => TryReference(road, out var reference) ? reference : road;

    internal IReadOnlyList<ProjectedLimitSign> OnReference(RouteEdge road) => sharedEvents.GetValue(road, reference =>
    {
        var signs = On(reference);
        if (!signs.Any(sign => sign.RoadSample.HasValue)) return signs;
        var mapped = new List<ProjectedLimitSign>(signs.Count);
        RouteEdge? sampled = null;
        foreach (var sign in signs)
        {
            if (sign.RoadSample is not { } location) { mapped.Add(sign); continue; }
            sampled ??= reference with { Points = SampledGeometry.Expand(reference.Points) };
            if (location.Segment >= sampled.Points.Count - 1)
                throw new NavigationContractException($"The road sign sample for {sign.SignId} is outside reference {reference.Id}.");
            mapped.Add(sign with
            {
                AlongMeters = RouteGeometry.StationAt(sampled, location.Segment, location.Fraction),
                Position = Vector3.Lerp(sampled.Points[location.Segment], sampled.Points[location.Segment + 1], (float)location.Fraction)
            });
        }
        return mapped;
    });
    internal bool ShareNativeStation(RouteEdge road,string first,string second)
    {
        if(road.ObservedLane is not null||road.LanePaths.Count<2)return true;
        if(!events.TryGetValue(LimitEdgeKey.Of(road),out var edge))return false;
        foreach(var lane in road.LanePaths)
        {
            var signs=edge.On(lane);
            var a=signs.FirstOrDefault(s=>s.SignId==first&&!s.Action.Unsupported);
            var b=signs.FirstOrDefault(s=>s.SignId==second&&!s.Action.Unsupported);
            if(a is not null&&b is not null&&Math.Abs(a.AlongMeters-b.AlongMeters)<=SignProjector.InterfaceToleranceMeters)return true;
        }
        return false;
    }
    internal RoadSpeedContext? Context(RouteEdge road)=>metadata.GetValueOrDefault(LimitEdgeKey.Of(road));
    internal bool Contains(RouteEdge road)=>events.TryGetValue(LimitEdgeKey.Of(road),out var edge)&&(edge.RouteReference is not null || edge.Contains(road.ObservedLane));
}
