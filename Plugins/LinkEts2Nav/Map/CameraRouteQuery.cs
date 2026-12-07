using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Map;

internal sealed record CameraRouteEvent(int Visit, RouteEdge Passage, CameraObservation Camera, CameraCrossing Entry,
    CameraActionPoint ActionPoint, double Along);

internal sealed record CameraRouteQuery(IReadOnlyList<RouteEdge> Path, IReadOnlyList<RouteEdge> References,
    int Visit, Vector3 Position, (double Along, int Segment, double Fraction) Sample, double Along,
    IReadOnlyList<CameraRouteEvent> Events)
{
    internal static CameraRouteQuery? Build(CameraProjectionIndex index, RoadPathSource paths, GameDataSnapshot game,
        (RouteComponent Path, int? Visit)? routeLocation = null)
    {
        if (game.Vehicle is not { } vehicle) return null;
        var position = new Vector3((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z);
        IReadOnlyList<RouteEdge> path;
        int? visit;
        if (game.RouteAvailability == RouteAvailability.Available)
        {
            if (routeLocation is { } located)
            {
                path = located.Path;
                visit = located.Visit;
            }
            else
            {
                var stable = game.NavigationRoute;
                var route = stable.FullRoute.Availability == RouteAvailability.Available ? stable.FullRoute : game.Route;
                var match = paths.MatchRouteVisit(position, vehicle.ForwardDirection, route, stable.CurrentNodeIndex);
                path = match.Path;
                visit = match.Visit;
            }
        }
        else if (game.RouteAvailability == RouteAvailability.None)
        {
            path = paths.GetPath(position, vehicle.ForwardDirection, game.Route, game.RouteAvailability);
            visit = new DirectedPathMatcher().MatchVisit(position, vehicle.ForwardDirection, path)?.Visit;
        }
        else return null;
        if (visit is not int current) return null;

        var prepared = new List<RouteEdge>();
        var events = new List<CameraRouteEvent>();
        double prefix = 0, player = 0;
        (double Along, int Segment, double Fraction) sample = default;
        for (int i = 0; i < path.Count; i++)
        {
            if (i > 0 && path[i - 1].EndNodeUid != path[i].StartNodeUid) break;
            var passage = index.For(path[i]);
            if (passage is null) break;
            var reference = passage.Reference;
            prepared.Add(reference);
            foreach (var camera in passage.Events)
                events.Add(new(i, path[i], camera.Camera, camera.Entry, camera.ActionPoint, prefix + camera.ActionPoint.Along));
            if (i == current)
            {
                if (RouteGeometry.ProjectOnEdge(reference, position) is not { } point) return null;
                sample = point;
                player = prefix + point.Along;
            }
            prefix += RouteGeometry.Length(reference);
        }
        return prepared.Count <= current ? null :
            new(path.Take(prepared.Count).ToArray(), prepared, current, position, sample, player, events);
    }
}
