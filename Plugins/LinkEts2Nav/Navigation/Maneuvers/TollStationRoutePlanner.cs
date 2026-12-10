using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Map;

internal sealed record TollStationRouteRange(SpecialStructureRouteRange Range, NavigationManeuver? Action, MapQueryIssue? Issue)
{
    internal bool ContainsVisit(int visit) => Range.ContainsVisit(visit);
    internal bool AwaitingExit => Action is null;
}

internal static class TollStationRoutePlanner
{
    private const string Station = "toll";

    internal static bool IsTollStation(string resource)
        => Path.GetFileNameWithoutExtension(resource).Contains("tollgate",StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<TollStationRouteRange> Build(IReadOnlyList<RouteEdge> route,RouteSnapshot sdkRoute,
        IReadOnlySet<ulong> stations,IReadOnlyList<RoundaboutRouteRange> roundabouts,RoadPathSource paths,
        IReadOnlyList<int> sourceNodeIndices,long firstNodeOrdinal,IReadOnlyList<double> starts)
    {
        if (stations.Count == 0) return [];
        string? Owner(int visit) => SpecialStructureRouteRanges.TryPrefabOwner(route[visit],out ulong uid)
            && stations.Contains(uid) && !roundabouts.Any(range=>range.ContainsVisit(visit)) ? Station : null;
        var ranges = new List<TollStationRouteRange>();
        foreach (var (_,range) in SpecialStructureRouteRanges.Find(route,sourceNodeIndices,firstNodeOrdinal,starts,Owner,(_,_)=>false))
        {
            int last=range.EndVisitIndexExclusive-1;
            var entry=route[range.StartVisitIndex];
            var exit=route[last];
            int lastNode=route is RouteComponent component?component.SourceNodeRanges[last].End:sourceNodeIndices[last]+1;
            bool closed=range.EndVisitIndexExclusive<route.Count
                || lastNode==sdkRoute.Nodes.Count-1&&exit.EndNodeUid==sdkRoute.ConfirmedGoalUid
                || paths.IsConfirmedTransportPassage(lastNode);
            if (!closed)
            {
                var issue=lastNode<sdkRoute.Nodes.Count-1?paths.DescribeRouteBoundary(lastNode,exit.EndNodeUid):null;
                ranges.Add(new(range,null,issue));
                continue;
            }
            string id=$"toll:{entry.StartNodeUid:X16}:visit:{range.EntryOrdinal}";
            ranges.Add(new(range,new(id,ManeuverKind.ApproachTollGate,range.StartMeters,entry.Id,exit.Id)
            {
                EntryDistanceMeters=range.StartMeters,EndDistanceMeters=range.EndMeters,JunctionId=id
            },null));
        }
        return ranges;
    }

    internal static NavigationManeuver BindPassage(NavigationManeuver action,IReadOnlyList<long> passages,int entryVisit)
    {
        if (action.Kind!=ManeuverKind.ApproachTollGate
            || SpecialStructureRouteRanges.PassageIdentity(passages,entryVisit) is not {} passage)
            return action;
        string id="toll:passage:"+passage;
        return action with {Id=id,JunctionId=id};
    }
}
