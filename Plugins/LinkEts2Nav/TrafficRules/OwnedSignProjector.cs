using System.Numerics;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

internal static class OwnedSignProjector
{
    private const double HeadingAlignment = 0.9961946980917455; // cos(5 degrees)

    internal static DirectedSignEvents Build(RouteEdge edge, bool forward,
        IEnumerable<(LimitSign Sign, SignReference Reference)> signs)
    {
        var events = new DirectedSignEvents(edge.LanePaths, matchNativeLane: true);
        var owned = signs.ToArray();
        if (edge.LanePaths.Count == 0)
        {
            var points = owned.Length > 0 ? SampledGeometry.Expand(edge.Points) : edge.Points;
            foreach (var (sign, reference) in owned)
            {
                if (reference.Curve >= 0 || reference.Forward != forward) continue;
                int segment = reference.Segment;
                var point = Vector3.Lerp(points[segment], points[segment + 1], (float)reference.Fraction);
                double station = Station(points, segment, reference.Fraction);
                events.Add(Event(sign, station, point) with { RoadSample = (segment, reference.Fraction) });
            }
            events.UseRouteReference(edge);
        }
        else
        {
            if (owned.Length > 0)
                foreach (var lane in edge.LanePaths)
                {
                    var points = SampledGeometry.Expand(lane.Points);
                    foreach (var (sign, reference) in owned)
                        if (FirstCrossing(lane, points, reference) is { } crossing)
                            events.Add(Event(sign, crossing.Along, crossing.Point), lane);
                }
            var shortest = edge.LanePaths.MinBy(lane => lane.LengthMeters)!;
            var referenceEdge = ReferenceEquals(edge.Points, shortest.Points) &&
                edge.SegmentStarts.SequenceEqual(shortest.SegmentStarts) ? edge
                : shortest.NativeGeometry is null ? edge with { Points = shortest.Points, SegmentStarts = shortest.SegmentStarts }
                : PrefabPathGeometry.WithReferenceLane(edge, shortest);
            events.UseRouteReference(referenceEdge, shortest);
        }
        events.Sort();
        return events;
    }

    private static ProjectedLimitSign Event(LimitSign sign, double along, Vector3 point)
        => new(sign.Id, along, point, sign.TemplateOverride || sign.OwnershipAmbiguous
            ? new(Unsupported: true) : sign.Action);

    private static (double Along, Vector3 Point)? FirstCrossing(PrefabLanePath lane, IReadOnlyList<Vector3> points, SignReference reference)
    {
        double along = 0;
        for (int c = 0; c < lane.CurveIndices.Count; c++)
        {
            int start = lane.CurveStartPointIndices[c];
            int end = c + 1 == lane.CurveIndices.Count ? points.Count : lane.CurveStartPointIndices[c + 1];
            for (int i = start + 1; i < end; i++)
            {
                var a = points[i - 1];
                var b = points[i];
                double length = RouteGeometry.SegmentLength(a, b);
                if (lane.CurveIndices[c] == reference.Curve && i - start - 1 == reference.Segment)
                    return (along + length * reference.Fraction, Vector3.Lerp(a, b, (float)reference.Fraction));
                if (Intersect(a, b, reference) is double fraction)
                    return (along + length * fraction, Vector3.Lerp(a, b, (float)fraction));
                along += length;
            }
        }
        return null;
    }

    private static double? Intersect(Vector3 a, Vector3 b, SignReference reference)
    {
        var direction = SignOwnershipGeometry.Horizontal(b - a);
        if (direction.LengthSquared() == 0 ||
            Vector3.Dot(Vector3.Normalize(direction), reference.Heading) < HeadingAlignment) return null;
        var relative = SignOwnershipGeometry.Horizontal(a - reference.Position);
        double fraction = -Vector3.Dot(relative, reference.Heading) / Vector3.Dot(direction, reference.Heading);
        if (fraction is < 0 or > 1) return null;
        var lateral = SignOwnershipGeometry.RightOf(reference.Heading);
        return Math.Abs(Vector3.Dot(relative + direction * (float)fraction, lateral)) <= 20 ? fraction : null;
    }

    private static double Station(IReadOnlyList<Vector3> points, int segment, double fraction)
    {
        double along = 0;
        for (int i = 1; i <= segment; i++) along += RouteGeometry.SegmentLength(points[i - 1], points[i]);
        return along + RouteGeometry.SegmentLength(points[segment], points[segment + 1]) * fraction;
    }
}
