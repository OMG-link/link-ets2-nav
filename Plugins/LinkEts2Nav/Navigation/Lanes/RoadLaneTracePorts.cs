using System.Numerics;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Core;

internal readonly record struct RoadLaneTracePort(int Slot,Vector3 Entrance,Vector3 Outlet);

internal static class RoadLaneTracePorts
{
    internal static bool Matches(Vector3 first,Vector3 second)
        =>Vector3.DistanceSquared(first,second)<=NativeLaneSeamIndex.MatchMeters*NativeLaneSeamIndex.MatchMeters;

    internal static RoadLaneTracePort? Find(RouteEdge road,IReadOnlyList<RoadLaneTracePort> ports,Vector3 point,bool upstream,int? roadSlot=null)
    {
        RoadLaneTracePort? result=null;
        foreach(var port in ports)
        {
            if(roadSlot is {} slot?port.Slot!=slot:!Matches(upstream?port.Outlet:port.Entrance,point))continue;
            if(result is {} first)
                throw new NavigationContractException($"Road {road.Id}, node {(upstream?road.EndNodeUid:road.StartNodeUid):X16}: "
                    +$"the native contact matches both slots {first.Slot} and {port.Slot}. Reproduce with LinkEts2Nav.Probe audit-native-lane-tracing.");
            result=port;
        }
        return result;
    }

    internal static bool HasPrefabEntrance(RouteEdge edge,Vector3 point)
    {
        var geometry=edge.LanePaths.FirstOrDefault()?.NativeGeometry;
        if(geometry?.Inputs.Count>0)
            return geometry.Inputs.Where(port=>port.NodeUid==edge.StartNodeUid)
                .Any(port=>Matches(point,AtPort(geometry,port.NodeUid,geometry.Curves.First(curve=>curve.Index==port.CurveIndex).Start)));
        return edge.LanePaths.Any(path=>path.Points.Count>0&&Matches(point,path.Points[0]));
    }

    internal static Vector3 AtPort(PrefabLanePath path,bool entrance)
        =>AtPort(path.NativeGeometry,entrance?path.EntryNodeUid:path.ExitNodeUid,entrance?path.Points[0]:path.Points[^1]);

    private static Vector3 AtPort(NativeLaneGeometry? geometry,ulong node,Vector3 point)
        =>point+new Vector3(0,geometry?.PortHeightOffsets.GetValueOrDefault(node)??0,0);
}
