using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Runtime;

public static class NavigationDestination
{
    /// <summary>Only the terminal occurrence of a confirmed SDK goal supplies a destination.</summary>
    public static NavigationManeuver? Find(RouteSnapshot sdkRoute,RouteComponent path,double terminalAlong,double vehicleAlong)
    {
        if(!IsTerminal(sdkRoute,path)||!double.IsFinite(vehicleAlong)||vehicleAlong<0)
            return null;
        if(!double.IsFinite(terminalAlong)||terminalAlong<vehicleAlong)return null;
        double remaining=terminalAlong-vehicleAlong;
        return new("destination:"+path[^1].EndNodeUid.ToString("X16"),ManeuverKind.Destination,remaining,path[^1].Id,path[^1].Id)
            {EndDistanceMeters=remaining};
    }

    internal static bool IsTerminal(RouteSnapshot sdkRoute,RouteComponent path)
        =>sdkRoute.ConfirmedGoalUid is {} goal&&sdkRoute.Nodes.Count>=2&&path.Count>0
            &&path.SourceNodeRanges[^1].End==sdkRoute.Nodes.Count-1&&path[^1].EndNodeUid==goal;

    internal static MissingMapObjects? PendingComponents(NearbyMapSnapshot nearby, ulong terminal)
    {
        var node = nearby.Map.Nodes.TryGetValue(terminal, out var raw) && raw is Node local
            ? local : nearby.PublishedObjects?.Node(terminal);
        if (node is null) return null;

        var missing = new List<MapObjectKey>();
        foreach (var reference in new[] { node.BackwardItem, node.ForwardItem }.OfType<IMapObject>()
                     .DistinctBy(item => item.Uid).OrderBy(item => item.Uid))
        {
            ulong uid = reference.Uid;
            if (nearby.Map.MapItems.ContainsKey(uid)) continue;
            var published = nearby.PublishedObjects;
            var known = reference as MapItem ?? published?.Item(uid);
            if (known is Prefab || known is null && published?.KnowsItem(uid) != true)
                missing.Add(new(MapObjectKind.Item, uid));
        }
        return missing.Count == 0 ? null : new(missing,
            $"Destination map data pending: terminal={terminal:X16}, missing objects=[{string.Join(", ", missing.Select(key => $"{key.Uid:X16}"))}].")
            { QueryAnchor = node.Position };
    }
}
