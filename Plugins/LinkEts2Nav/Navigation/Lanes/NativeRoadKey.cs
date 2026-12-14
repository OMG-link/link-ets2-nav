namespace LinkEts2Nav.Core;

public sealed record NativeRoadKey(string Id,ulong StartNodeUid,ulong EndNodeUid)
{
    public static NativeRoadKey Of(RouteEdge edge)=>new(edge.Id,edge.StartNodeUid,edge.EndNodeUid);
}
