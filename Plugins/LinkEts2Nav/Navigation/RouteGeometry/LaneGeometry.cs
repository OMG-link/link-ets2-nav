using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal sealed record LaneGeometrySample(RouteEdge Passage, int EntrySlot, int ExitSlot, IReadOnlyList<Vector3> Points,
    bool PlayerAllowed, IReadOnlyList<int> Breaks)
{
    internal IReadOnlyList<Vector3> ReferencePoints { get; init; } = Points;
    internal string Slot => $"{EntrySlot}->{ExitSlot}";
    internal double Length => RouteGeometry.Length(Passage with { Points = ReferencePoints, SegmentStarts = Breaks });
}

internal static class LaneGeometry
{
    internal static IEnumerable<LaneGeometrySample> RoadLanes(GameDataManager data, Road road, bool materialize = true)
    {
        var navigation = data.RoadNavigationForWindow(road);
        if (navigation is null) yield break;
        foreach (bool forward in new[] { true, false })
        {
            var direction = navigation.Direction(forward);
            var permission = data.TrafficDefinitions.RoadLanePlayerAccess(road, forward);
            bool allowed = data.TrafficDefinitions.RoadPlayerAccess(road, forward) != false;
            var reference = materialize ? SampledGeometry.Expand(direction.Points) : direction.Points;
            for (int i = 0; i < direction.LaneCount; i++)
            {
                int order = road.LeftHandTraffic ? direction.LaneCount - 1 - i : i;
                bool permitted = allowed && (permission?.Count != direction.LaneCount || permission[order] != false);
                double offset = direction.LaneCenterOffsets[i] * (forward ? 1 : -1);
                var source = direction.Geometry;
                var geometry = new UniformCurveGeometry(source.Count - 1,
                    index => OffsetAt(source, offset, index),
                    () => Offset(source, offset));
                IReadOnlyList<Vector3> points = geometry;
                if (materialize)
                {
                    points = Offset(reference, offset);
                    geometry.Measure(points);
                }
                yield return new LaneGeometrySample(navigation.Edge(forward), i, i, points, permitted, [])
                    { ReferencePoints = geometry };
            }
        }
    }

    internal static IEnumerable<LaneGeometrySample> PrefabLanes(IEnumerable<RouteEdge> paths)
    {
        foreach (var path in paths)
        foreach (var lane in path.LanePaths)
            yield return new(path, lane.EntryLane, lane.ExitLane, lane.Points, true,
                lane.SegmentStarts);
    }

    internal static Vector3 Horizontal(Vector3 vector) => new(vector.X, 0, vector.Z);
    internal static Vector3 RightOf(Vector3 heading) => new(-heading.Z, 0, heading.X);

    internal static Vector3[] Offset(IReadOnlyList<Vector3> points, double offset)
    {
        var source = SampledGeometry.Expand(points);
        var result = new Vector3[source.Count];
        for (int i = 0; i < source.Count; i++)
            result[i] = OffsetAt(source, offset, i);
        return result;
    }

    internal static Vector3 OffsetAt(IReadOnlyList<Vector3> points, double offset, int index)
    {
        var tangent = Horizontal(points[Math.Min(index + 1, points.Count - 1)] - points[Math.Max(0, index - 1)]);
        var right = tangent.LengthSquared() > 0 ? RightOf(Vector3.Normalize(tangent)) : Vector3.Zero;
        return points[index] + right * (float)offset;
    }
}
