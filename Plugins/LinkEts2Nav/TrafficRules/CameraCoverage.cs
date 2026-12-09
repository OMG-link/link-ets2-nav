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
    internal IReadOnlyList<Vector3> ReferencePoints { get; init; } = Points;
    internal string Slot => $"{EntrySlot}->{ExitSlot}";
    internal double Length => RouteGeometry.Length(Passage with { Points = ReferencePoints, SegmentStarts = Breaks });
}

internal static class CameraCoverage
{
    internal static IEnumerable<CameraLane> RoadLanes(GameDataManager data, Road road, bool materialize = true)
    {
        var navigation = data.RoadNavigationForWindow(road);
        if (navigation is null) yield break;
        foreach (bool forward in new[] { true, false })
        {
            var direction = navigation.Direction(forward);
            var permission = data.SpeedLimits.RoadLanePlayerAccess(road, forward);
            bool allowed = data.SpeedLimits.RoadPlayerAccess(road, forward) != false;
            var reference = materialize ? SampledGeometry.Expand(direction.Points) : direction.Points;
            for (int i = 0; i < direction.LaneCount; i++)
            {
                int order = road.LeftHandTraffic ? direction.LaneCount - 1 - i : i;
                bool permitted = allowed && (permission?.Count != direction.LaneCount || permission[order] != false);
                double offset = direction.LaneCenterOffsets[i] * (forward ? 1 : -1);
                var source = direction.Geometry;
                var geometry = new UniformCurveGeometry(source.Count - 1,
                    index => SignOwnershipGeometry.OffsetAt(source, offset, index),
                    () => SignOwnershipGeometry.Offset(source, offset));
                IReadOnlyList<Vector3> points = geometry;
                if (materialize)
                {
                    points = SignOwnershipGeometry.Offset(reference, offset);
                    geometry.Measure(points);
                }
                yield return new CameraLane(navigation.Edge(forward), i, i, points, permitted, [])
                    { ReferencePoints = geometry };
            }
        }
    }

    internal static IEnumerable<CameraLane> PrefabLanes(IEnumerable<RouteEdge> paths)
    {
        foreach (var path in paths)
        foreach (var lane in path.LanePaths)
            yield return new(path, lane.EntryLane, lane.ExitLane, lane.Points, true,
                lane.SegmentStarts);
    }

    internal static CameraCrossing? FirstEntry(CameraObservation camera, CameraLane lane,
        Func<CameraLane, IEnumerable<CameraLane>>? predecessors = null)
    {
        if (camera.TriggerDistanceMeters <= 0) return null;
        var points = SampledGeometry.Expand(lane.Points);
        double radiusSquared = (double)camera.TriggerDistanceMeters * camera.TriggerDistanceMeters;
        double along = 0;
        int nextBreak = 0;
        int partStart = 0;
        for (int i = 1; i < points.Count; i++)
        {
            if (nextBreak < lane.Breaks.Count && lane.Breaks[nextBreak] == i)
            {
                nextBreak++;
                partStart = i;
                continue;
            }
            var a = points[i - 1];
            var b = points[i];
            var step = b - a;
            double length = RouteGeometry.SegmentLength(a, b);
            if (length > 0 && Dot(step, camera.TravelDirection) > 0)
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
            along += length;
        }
        return null;

        bool OutsideImmediatelyBefore(Vector3 endpoint, Vector3 before)
            => Dot(endpoint - camera.MonitoredPosition, endpoint - before) <= 0;

        bool EnteredFromOutside(int index, Vector3 endpoint)
        {
            for (int before = index - 2; before >= partStart; before--)
                if (points[before] != endpoint) return OutsideImmediatelyBefore(endpoint, points[before]);
            if (partStart > 0)
            {
                var beforeSeam = points[partStart - 1];
                if (Vector3.DistanceSquared(endpoint, beforeSeam) > .000001f)
                    return Vector3.DistanceSquared(beforeSeam, camera.MonitoredPosition) >= radiusSquared;
                for (int before = partStart - 2; before >= 0; before--)
                    if (points[before] != endpoint) return OutsideImmediatelyBefore(endpoint, points[before]);
                return false;
            }
            bool outside = false;
            foreach (var incoming in predecessors?.Invoke(lane) ?? [])
            {
                var before = SampledGeometry.Expand(incoming.Points);
                if (before.Count < 2 ||
                    Vector3.Distance(before[^1], endpoint) > LaneRouteConnections.NativeSeamMeters) continue;
                // Keep examining matching predecessors so unavailable neighbors
                // cannot make a shared boundary depend on window load order.
                int part = incoming.Breaks.Count == 0 ? 0 : incoming.Breaks[^1];
                for (int i = before.Count - 2; i >= part; i--)
                {
                    if (Vector3.DistanceSquared(before[i], before[^1]) <= .000001f) continue;
                    outside |= OutsideImmediatelyBefore(endpoint, before[i]);
                    break;
                }
            }
            return outside;
        }
    }

    private static double Dot(Vector3 a, Vector3 b)
        => (double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z;
}
