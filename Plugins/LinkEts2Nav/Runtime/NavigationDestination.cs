using LinkEts2Nav.Core;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

public static class NavigationDestination
{
    /// <summary>Only the terminal occurrence of a confirmed SDK goal supplies a destination.</summary>
    public static NavigationManeuver? Find(RouteSnapshot sdkRoute,RouteComponent path,double vehicleAlong)
    {
        if(sdkRoute.ConfirmedGoalUid is not {} goal || sdkRoute.Nodes.Count<2 || path.Count==0
            || path.SourceNodeRanges[^1].End!=sdkRoute.Nodes.Count-1 || path[^1].EndNodeUid!=goal
            || !double.IsFinite(vehicleAlong) || vehicleAlong<0)
            return null;
        double length=path.Sum(RouteGeometry.Length);
        if(!double.IsFinite(length)||length<vehicleAlong)return null;
        double remaining=length-vehicleAlong;
        return new("destination:"+goal.ToString("X16"),ManeuverKind.Destination,remaining,path[^1].Id,path[^1].Id)
            {EndDistanceMeters=remaining};
    }
}
