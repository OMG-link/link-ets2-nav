using LinkEts2Nav.Core;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>Map facts used by route maneuver detection around one visit.</summary>
internal sealed class NavigationStructureEvidence(NearbyMapSnapshot snapshot,IReadOnlyList<RouteEdge> edges)
{
    private readonly NativeLaneGraph graph=snapshot.NativeGraph??new(edges,[],snapshot.TraceStructures());
    private readonly ILookup<ulong,RouteEdge> incoming=edges.ToLookup(edge=>edge.EndNodeUid);
    private readonly Dictionary<NativeRoadKey,Visit> visits=[];
    private readonly MapRetryContext context=new(snapshot,0);
    private readonly ILookup<ulong,RoundaboutStructure> ringsByNode=snapshot.RoadStructures.Values.DistinctBy(ring=>ring.Id)
        .SelectMany(ring=>ring.InternalNodes.Concat(ring.EntryPorts.Select(port=>port.NodeUid))
            .Concat(ring.ExitPorts.Select(port=>port.BoundaryNodeUid)).Distinct().Select(node=>(node,ring)))
        .ToLookup(item=>item.node,item=>item.ring);

    internal bool Published(MapObjectKey key)=>context.Contains(key);
    internal CompanyPlace? Company(ulong uid)=>snapshot.Companies.AtTerminal(uid);
    private IReadOnlySet<ulong> Borders=>snapshot.BorderStations;
    internal bool SameBorder(RouteEdge edge,NavigationStructureEvidence other)
        => ReferenceEquals(Borders,other.Borders)||BorderStationRoutePlanner.Contains(Borders,edge)==BorderStationRoutePlanner.Contains(other.Borders,edge);
    private IReadOnlySet<ulong> TollStations=>snapshot.TollStations;
    internal bool SameToll(RouteEdge edge,NavigationStructureEvidence other)
        =>ReferenceEquals(snapshot.TollStations,other.TollStations)
            || !SpecialStructureRouteRanges.TryPrefabOwner(edge,out ulong prefab)
            || snapshot.TollStations.Contains(prefab)==other.TollStations.Contains(prefab);

    internal IEnumerable<(ulong Entrance,int EntranceIndex,ulong Exit,int ExitIndex)> FerryCalls(RouteSnapshot route)
        => snapshot.Ferries?.OnRoute(route).Where(leg=>!leg.Source.Train)
            .Select(leg=>(leg.EntranceUid,leg.EntranceIndex,leg.ExitUid,leg.ExitIndex))??[];

    internal Visit For(RouteEdge edge)
    {
        var key=NativeRoadKey.Of(edge);
        if(visits.TryGetValue(key,out var evidence))return evidence;
        var local=graph.InPrefab(edge);
        var candidates=new HashSet<RouteEdge>(ReferenceEqualityComparer.Instance);
        if(NativeLaneGraph.Prefab(edge) is not null)
        {
            foreach(var member in local)
            {
                candidates.Add(member);
                if(member.StartNodeUid==edge.StartNodeUid&&member.EndNodeUid!=edge.EndNodeUid)
                    foreach(var exit in graph.From(member.EndNodeUid).Where(candidate=>NativeLaneGraph.Prefab(candidate) is null))
                        candidates.Add(exit);
            }
            if(edge.LanePaths.Count>0&&edge.Junction?.IsJunction!=true)
            {
                // Component lane roles can depend on the native approach or continuation
                // within the same half-kilometre window used by the lane classifiers.
                Explore(edge.StartNodeUid,node=>incoming[node],candidate=>candidate.StartNodeUid);
                Explore(edge.EndNodeUid,graph.From,candidate=>candidate.EndNodeUid);
            }
        }
        else foreach(var candidate in graph.From(edge.EndNodeUid).Where(candidate=>NativeLaneGraph.Prefab(candidate) is null))
            candidates.Add(candidate);
        var rings=ringsByNode[edge.StartNodeUid].Concat(ringsByNode[edge.EndNodeUid]);
        if(ulong.TryParse(NativeLaneGraph.Prefab(edge),System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture,out ulong uid)&&snapshot.RoadStructures.TryGetValue(uid,out var owner))
            rings=rings.Append(owner);
        var affectedRings=rings.DistinctBy(ring=>ring.Id).OrderBy(ring=>ring.Id,StringComparer.Ordinal).ToArray();
        return visits[key]=new(candidates.OrderBy(candidate=>candidate.StartNodeUid).ThenBy(candidate=>candidate.EndNodeUid)
            .ThenBy(candidate=>candidate.Id,StringComparer.Ordinal).ToArray(),affectedRings,graph.TraceStructures);

        void Explore(ulong node,Func<ulong,IEnumerable<RouteEdge>> adjoining,Func<RouteEdge,ulong> other)
        {
            var queue=new PriorityQueue<ulong,double>();
            var visited=new HashSet<ulong>();
            queue.Enqueue(node,0);
            while(queue.TryDequeue(out var current,out var distance))
            {
                if(distance>ComponentContinuity.WindowMeters||!visited.Add(current))continue;
                foreach(var candidate in adjoining(current))
                {
                    candidates.Add(candidate);
                    var next=other(candidate);
                    if(!visited.Contains(next))queue.Enqueue(next,distance+RouteGeometry.Length(candidate));
                }
            }
        }
    }

    internal sealed record Visit(IReadOnlyList<RouteEdge> Graph,IReadOnlyList<RoundaboutStructure> Rings,LaneTraceStructures Structures)
    {
        internal bool Same(Visit other)=>ReferenceEquals(this,other)
            || Graph.Count==other.Graph.Count&&Graph.Zip(other.Graph).All(pair=>RoutePassageEvidence.Same(pair.First,pair.Second)
                &&SameStructure(pair.First,pair.Second,other.Structures))
            && Rings.Count==other.Rings.Count&&Rings.Zip(other.Rings).All(pair=>SameRing(pair.First,pair.Second));

        private bool SameStructure(RouteEdge edge,RouteEdge other,LaneTraceStructures otherStructures)
        {
            if(ReferenceEquals(Structures,otherStructures))return true;
            var state=Structures.At(edge,out var issue);
            return state==otherStructures.At(other,out var otherIssue)
                &&(issue?.Keys??[]).SequenceEqual(otherIssue?.Keys??[]);
        }

        private static bool SameRing(RoundaboutStructure a,RoundaboutStructure b)
            => ReferenceEquals(a,b)||a.Id==b.Id&&a.RingLength==b.RingLength&&a.SpecialDefinitionId==b.SpecialDefinitionId
                &&a.PrefabUids.SequenceEqual(b.PrefabUids)&&a.Ring.SequenceEqual(b.Ring)&&a.Geometry.SequenceEqual(b.Geometry)
                &&a.BearingFrame==b.BearingFrame&&a.InternalNodes.SetEquals(b.InternalNodes)&&a.EntryPorts.SequenceEqual(b.EntryPorts)
                &&a.ExitPorts.Count==b.ExitPorts.Count&&a.ExitPorts.Zip(b.ExitPorts).All(pair=>
                    pair.First with{DepartureBranches=[],Branches=[]}==pair.Second with{DepartureBranches=[],Branches=[]}
                    &&pair.First.DepartureBranches.SequenceEqual(pair.Second.DepartureBranches)&&pair.First.Branches.SequenceEqual(pair.Second.Branches))
                &&a.Exits.Count==b.Exits.Count
                &&a.Exits.Zip(b.Exits).All(pair=>pair.First.NodeUid==pair.Second.NodeUid&&pair.First.Branches.SequenceEqual(pair.Second.Branches));
    }
}
