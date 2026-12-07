using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal readonly record struct CameraIdentity(ulong Source, int Locator)
{
    public override string ToString() => FormattableString.Invariant($"{Source:x}:{Locator}");
}

internal readonly record struct CameraCrossing(Vector3 Position, double Along, int Segment, double Fraction);

internal sealed record CameraLane(RouteEdge Passage, int EntrySlot, int ExitSlot, IReadOnlyList<Vector3> Points,
    bool PlayerAllowed, IReadOnlyList<int> Breaks)
{
    internal string Slot => $"{EntrySlot}->{ExitSlot}";
    internal double Length => RouteGeometry.Length(Passage with { Points = Points, SegmentStarts = [] });
}

internal static class CameraCoverage
{
    internal static IEnumerable<CameraLane> RoadLanes(GameDataManager data, Road road)
    {
        var navigation = data.RoadNavigationForWindow(road);
        if (navigation is null) yield break;
        foreach (bool forward in new[] { true, false })
        {
            var direction = navigation.Direction(forward);
            var permission = data.SpeedLimits.RoadLanePlayerAccess(road, forward);
            bool allowed = data.SpeedLimits.RoadPlayerAccess(road, forward) != false;
            for (int i = 0; i < direction.LaneCount; i++)
            {
                int order = road.LeftHandTraffic ? direction.LaneCount - 1 - i : i;
                bool permitted = allowed && (permission?.Count != direction.LaneCount || permission[order] != false);
                var points = SignOwnershipGeometry.Offset(direction.Points, direction.LaneCenterOffsets[i] * (forward ? 1 : -1));
                yield return new(navigation.Edge(forward), i, i, points, permitted, []);
            }
        }
    }

    internal static IEnumerable<CameraLane> PrefabLanes(IEnumerable<RouteEdge> paths)
    {
        foreach (var path in paths)
        foreach (var lane in path.LanePaths)
            yield return new(path, lane.EntryLane, lane.ExitLane, lane.Points, true,
                lane.CurveStartPointIndices.Skip(1).ToArray());
    }

    internal static CameraCrossing? FirstEntry(CameraObservation camera, CameraLane lane,
        Func<CameraLane, IEnumerable<CameraLane>>? predecessors = null)
    {
        if (camera.TriggerDistanceMeters <= 0) return null;
        var points = lane.Points;
        double radiusSquared = (double)camera.TriggerDistanceMeters * camera.TriggerDistanceMeters;
        double along = 0;
        for (int i = 1; i < points.Count; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            var step = b - a;
            double length = Vector3.Distance(a, b);
            bool seam = lane.Breaks.Contains(i);
            if (!seam && length > 0 && Dot(step, camera.TravelDirection) > 0)
            {
                var delta = a - camera.MonitoredPosition;
                double squared = Dot(step, step);
                double halfB = Dot(delta, step);
                double c = Dot(delta, delta) - radiusSquared;
                double discriminant = halfB * halfB - squared * c;
                if (halfB < 0 && c >= 0 && discriminant > 0)
                {
                    double fraction = c / (-halfB + Math.Sqrt(discriminant));
                    if (fraction < 1 && (fraction > 0 || EnteredFromOutside(i, a)))
                        return new(Vector3.Lerp(a, b, (float)fraction), along + length * fraction, i - 1, fraction);
                }
            }
            // Passage lengths include the sampled curve seams, even though a seam
            // cannot itself create a sphere entry.
            along += length;
        }
        return null;

        bool OutsideImmediatelyBefore(Vector3 endpoint, Vector3 before)
            => Dot(endpoint - camera.MonitoredPosition, endpoint - before) <= 0;

        bool EnteredFromOutside(int index, Vector3 endpoint)
        {
            for (int before = index - 2; before >= 0; before--)
                if (points[before] != endpoint) return OutsideImmediatelyBefore(endpoint, points[before]);
            bool outside = false;
            foreach (var incoming in predecessors?.Invoke(lane) ?? [])
            {
                if (incoming.Points.Count < 2 ||
                    Vector3.Distance(incoming.Points[^1], endpoint) > LaneRouteConnections.NativeSeamMeters) continue;
                // Keep examining matching predecessors so unavailable neighbors
                // cannot make a shared boundary depend on window load order.
                outside |= incoming.Points.Reverse()
                    .SkipWhile(point => Vector3.DistanceSquared(point, incoming.Points[^1]) <= .000001f)
                    .Take(1).Any(point => OutsideImmediatelyBefore(endpoint, point));
            }
            return outside;
        }
    }

    private static double Dot(Vector3 a, Vector3 b)
        => (double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z;
}
