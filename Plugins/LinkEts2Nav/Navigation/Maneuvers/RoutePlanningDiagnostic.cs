namespace LinkEts2Nav.Core;

internal sealed record RoutePlanningDiagnostic(int Visit, string? Component, ulong Entrance, ulong Outlet,
    string Reason, RoadForkDiagnostic? Fork = null)
{
    internal static RoutePlanningDiagnostic At(int visit, RouteEdge edge, string reason, RoadForkDiagnostic? fork = null)
        => new(visit, fork?.Prefab ?? NativeLaneGraph.Prefab(edge) ?? edge.Id,
            edge.StartNodeUid, edge.EndNodeUid, reason, fork);

    internal string Message => "Route connection resolution failed inside the loaded continuous route: "
        + (Component is null ? "" : $"object={Component}, ")
        + $"entrance={Entrance:X16}, outlet={Outlet:X16}, reason={Reason}";
}
