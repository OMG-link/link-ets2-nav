using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Map;

internal static class BorderStationRoutePlanner
{
    internal const double MergeGapMeters=500;

    internal static SpecialStructurePassage[] Build(IReadOnlyList<RouteEdge> route,RouteSnapshot sdk,
        IReadOnlySet<ulong> stations,RoadPathSource paths,IReadOnlyList<int> sourceNodeIndices,long firstNodeOrdinal,IReadOnlyList<double> starts)
    {
        if(stations.Count==0)return [];
        object marker=new();
        var parts=SpecialStructureRouteRanges.Find(route,sourceNodeIndices,firstNodeOrdinal,starts,
            visit=>Contains(stations,route[visit])?marker:null,(_,_)=>false).Select(part=>part.Range).ToArray();
        var result=new List<SpecialStructurePassage>();
        for(int index=0;index<parts.Length;index++)
        {
            var passage=parts[index];
            while(index+1<parts.Length&&parts[index+1].StartMeters-passage.EndMeters<=MergeGapMeters)
            {
                var next=parts[++index];
                passage=passage with {EndVisitIndexExclusive=next.EndVisitIndexExclusive,EndMeters=next.EndMeters};
            }

            var entry=route[passage.StartVisitIndex];
            var exit=route[passage.EndVisitIndexExclusive-1];
            int nodeIndex=SpecialStructureRouteRanges.EndNodeIndex(route,sourceNodeIndices,route.Count-1);
            bool closed=index+1<parts.Length||starts[^1]-passage.EndMeters>MergeGapMeters
                ||SpecialStructureRouteRanges.HasConfirmedEnd(sdk,paths,nodeIndex,route[^1].EndNodeUid);
            bool startsInside=passage.EntryOrdinal==0;
            var issue=!closed&&nodeIndex<sdk.Nodes.Count-1?paths.DescribeRouteBoundary(nodeIndex,route[^1].EndNodeUid):null;
            var kind=ManeuverKind.ApproachBorderStation;
            string id=$"border:{entry.StartNodeUid:X16}:visit:{passage.EntryOrdinal}";
            var action=closed&&!startsInside?new NavigationManeuver(id,kind,passage.StartMeters,entry.Id,exit.Id)
                {EntryDistanceMeters=passage.StartMeters,EndDistanceMeters=passage.EndMeters,JunctionId=id}:null;
            result.Add(new(passage,action,issue,startsInside,closed));
        }
        return result.ToArray();
    }

    internal static bool Contains(IReadOnlySet<ulong> stations,RouteEdge edge)
        =>(SpecialStructureRouteRanges.TryPrefabOwner(edge,out ulong uid)
            ||ulong.TryParse(edge.Id,System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture,out uid))
            &&stations.Contains(uid);
}
