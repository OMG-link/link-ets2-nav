using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Map;

internal static class TollStationRoutePlanner
{
    private const string Station = "toll";

    internal static bool IsTollStation(string resource)
        => Path.GetFileNameWithoutExtension(resource).Contains("tollgate",StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<SpecialStructurePassage> Build(IReadOnlyList<RouteEdge> route,RouteSnapshot sdkRoute,
        IReadOnlySet<ulong> stations,IReadOnlyList<RoundaboutRouteRange> roundabouts,RoadPathSource paths,
        IReadOnlyList<int> sourceNodeIndices,long firstNodeOrdinal,IReadOnlyList<double> starts)
    {
        if (stations.Count == 0) return [];
        string? Owner(int visit) => SpecialStructureRouteRanges.TryPrefabOwner(route[visit],out ulong uid)
            && stations.Contains(uid) && !roundabouts.Any(range=>range.ContainsVisit(visit)) ? Station : null;
        var ranges = new List<SpecialStructurePassage>();
        foreach (var (_,range) in SpecialStructureRouteRanges.Find(route,sourceNodeIndices,firstNodeOrdinal,starts,Owner,(_,_)=>false))
        {
            int last=range.EndVisitIndexExclusive-1;
            var exit=route[last];
            int lastNode=SpecialStructureRouteRanges.EndNodeIndex(route,sourceNodeIndices,last);
            bool closed=range.EndVisitIndexExclusive<route.Count
                || SpecialStructureRouteRanges.HasConfirmedEnd(sdkRoute,paths,lastNode,exit.EndNodeUid);
            ranges.Add(new(range,ManeuverKind.ApproachTollGate,Closed:closed)
                {MissingExit=!closed&&lastNode<sdkRoute.Nodes.Count-1?(lastNode,exit.EndNodeUid):null});
        }
        return ranges;
    }

}
