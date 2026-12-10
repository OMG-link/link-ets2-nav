using System.Globalization;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

/// <summary>Determines whether a player-permitted native path between the SDK ports crosses a toll barrier.</summary>
internal static class TollRoutePassage
{
    public static MapQueryResult<bool> Build(RouteEdge edge,TollGateMap gates)
    {
        if(!ulong.TryParse(NativeLaneGraph.Prefab(edge),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out ulong prefab))
            return MapQueryResult<bool>.Ready(false);
        if(gates.Dependency(prefab) is {} missing)return MapQueryResult<bool>.Unavailable(missing);
        var barriers=gates.ForPrefab(prefab);
        if(!barriers.Any())return MapQueryResult<bool>.Ready(false);
        var geometry=edge.LanePaths.FirstOrDefault()?.NativeGeometry;
        MapQueryResult<bool> Invalid(string reason)=>MapQueryResult<bool>.Unavailable(new MapQueryFailure(
            MapQueryFailureKind.InvalidData,$"Toll passage {edge.Id} ({edge.StartNodeUid:X16} -> {edge.EndNodeUid:X16}): {reason}."));
        if(geometry is null)return Invalid("no native lane geometry");

        var curves=geometry.Curves.ToDictionary(curve=>curve.Index);
        var entries=geometry.Inputs.Where(port=>port.NodeUid==edge.StartNodeUid).Select(port=>port.CurveIndex).ToArray();
        var exits=geometry.Outputs.Where(port=>port.NodeUid==edge.EndNodeUid).Select(port=>port.CurveIndex).ToHashSet();
        if(entries.Length==0||exits.Count==0||entries.Concat(exits).Any(index=>!curves.ContainsKey(index))
            ||curves.Values.Any(curve=>curve.Next.Any(next=>!curves.ContainsKey(next))))
            return Invalid("invalid native route ports or curve links");

        var ports=geometry.Outputs.Select(port=>port.CurveIndex).ToHashSet();
        IEnumerable<int> Next(int index)=>ports.Contains(index)?[]:curves[index].Next;
        var previous=curves.Keys.SelectMany(index=>Next(index).Select(next=>(Next:next,Previous:index)))
            .ToLookup(link=>link.Next,link=>link.Previous);
        var toExit=Reach(exits,index=>previous[index]);
        var live=Reach(entries.Where(toExit.Contains),index=>Next(index).Where(toExit.Contains));
        if(!exits.Overlaps(live))return Invalid("no player-permitted path reaches the selected outlet");
        bool Verified(int index)=>live.Contains(index)&&curves[index].MapIssue is null;
        var verifiedToExit=Reach(exits.Where(Verified),index=>previous[index].Where(Verified));
        var verified=Reach(entries.Where(verifiedToExit.Contains),index=>Next(index).Where(verifiedToExit.Contains));
        if(barriers.Any(barrier=>verified.Contains(barrier.CurveIndex)))return MapQueryResult<bool>.Ready(true);
        var issues=live.Select(index=>curves[index].MapIssue).OfType<MapQueryIssue>().ToArray();
        var keys=issues.OfType<MissingMapObjects>().SelectMany(issue=>issue.Keys).ToArray();
        if(keys.Length!=0)return MapQueryResult<bool>.Unavailable(new MissingMapObjects(keys,$"Toll passage {edge.Id} needs its native lane evidence."));
        return issues.FirstOrDefault() is {} issue?MapQueryResult<bool>.Unavailable(issue):MapQueryResult<bool>.Ready(false);
    }

    private static HashSet<int> Reach(IEnumerable<int> starts,Func<int,IEnumerable<int>> next)
    {
        var reached=new HashSet<int>();
        var pending=new Stack<int>(starts);
        while(pending.TryPop(out int index))
            if(reached.Add(index))
                foreach(int neighbour in next(index))pending.Push(neighbour);
        return reached;
    }
}
