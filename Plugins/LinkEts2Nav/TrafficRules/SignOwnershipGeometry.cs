using System.Numerics;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

internal readonly record struct SignReference(
    bool Forward, int Curve, int Segment, double Fraction, Vector3 Position, Vector3 Heading, double Score);

internal sealed class SignOwnershipGeometry
{
    internal readonly record struct Line(IReadOnlyList<Vector3> Points, bool Forward = true, int Curve = -1,
        IReadOnlyList<Vector3>? Left = null, IReadOnlyList<Vector3>? Right = null);

    private const double MaximumDistance = 20;
    internal IReadOnlyList<Line> Lines { get; }

    internal SignOwnershipGeometry(IEnumerable<Line> lines) => Lines = lines.ToArray();

    internal static SignOwnershipGeometry Road(RoadNavigationData navigation)
    {
        return new(new[] { true, false }.SelectMany(forward =>
        {
            var direction = navigation.Direction(forward);
            if (direction.LaneCount == 0 || direction.Range is not { } range) return [];
            double sign = forward ? 1 : -1;
            var points = SampledGeometry.Expand(direction.Points);
            var left = Offset(points, sign * range.Minimum);
            var right = Offset(points, sign * range.Maximum);
            return direction.LaneCenterOffsets.Select(offset =>
                new Line(Offset(points, sign * offset), forward, Left: left, Right: right));
        }));
    }

    internal static SignOwnershipGeometry Prefab(IEnumerable<RouteEdge> paths)
        => new(paths.SelectMany(path => path.LanePaths)
            .SelectMany(lane => lane.CurveIndices.Select((curve, i) => (lane, curve, i)))
            .DistinctBy(item => item.curve)
            .Select(item =>
            {
                var (lane, curve, i) = item;
                if (lane.Points is CurveChainGeometry geometry) return new Line(geometry.Curve(i).ToArray(), Curve: curve);
                int start = lane.CurveStartPointIndices[i];
                int end = i + 1 == lane.CurveIndices.Count ? lane.Points.Count : lane.CurveStartPointIndices[i + 1];
                return new Line(lane.Points.Skip(start).Take(end - start).ToArray(), Curve: curve);
            }));

    internal SignReference? Reference(SignPosition sign)
    {
        var direction = Horizontal(sign.Direction);
        if (!float.IsFinite(direction.X) || direction.LengthSquared() < .0001f) return null;
        direction = Vector3.Normalize(direction);
        SignReference? best = null;
        foreach (var line in Lines)
        for (int i = 1; i < line.Points.Count; i++)
        {
            var a = line.Points[i - 1];
            var b = line.Points[i];
            var step = Horizontal(b - a);
            double lengthSquared = step.LengthSquared();
            if (lengthSquared <= 0) continue;
            var heading = Vector3.Normalize(step);
            var relative = Horizontal(sign.Position - a);
            double dot = Math.Clamp(Vector3.Dot(direction, heading), -1, 1);
            if (dot <= 0) continue;

            bool inside = line.Left is { } left && line.Right is { } right &&
                WithinStrip(sign.Position, left[i - 1], right[i - 1], left[i], right[i], 0);
            double scaledAngle = 0;
            if (!inside)
            {
                var lateral = RightOf(heading);
                bool toward = Vector3.Dot(relative, lateral) * Vector3.Dot(direction, lateral) < 0;
                double threshold = toward ? 50 : 20;
                scaledAngle = Math.Acos(dot) * 180 / Math.PI / threshold;
                if (scaledAngle > 1 + 1e-6) continue;
            }

            double minimum = 0, maximum = 1;
            double high = (double)sign.Position.Y + 1.6f, low = (double)sign.Position.Y - 5.5;
            double rise = b.Y - a.Y;
            if (rise == 0)
            {
                if (a.Y < low || a.Y > high) continue;
            }
            else
            {
                double first = (low - a.Y) / rise, second = (high - a.Y) / rise;
                minimum = Math.Max(0, Math.Min(first, second));
                maximum = Math.Min(1, Math.Max(first, second));
                if (minimum > maximum) continue;
            }
            double fraction = Math.Clamp(Vector3.Dot(relative, step) / lengthSquared, minimum, maximum);
            var delta = relative - step * (float)fraction;
            double distanceSquared = delta.LengthSquared();
            if (distanceSquared > MaximumDistance * MaximumDistance) continue;
            double score = 10 * (1 - distanceSquared / (MaximumDistance * MaximumDistance)) +
                10 * (1 - Math.Min(1, scaledAngle * scaledAngle));
            if (best is null || score > best.Value.Score)
                best = new(line.Forward, line.Curve, i - 1, fraction, Vector3.Lerp(a, b, (float)fraction), heading, score);
        }
        return best;
    }

    internal bool WithinRoadRadius(Vector3 position)
    {
        foreach (var line in Lines.DistinctBy(line => line.Forward))
        {
            var left = line.Left!;
            var right = line.Right!;
            for (int i = 1; i < left.Count; i++)
                if (WithinStrip(position, left[i - 1], right[i - 1], left[i], right[i], SignComponentShape.Radius)) return true;
        }
        return false;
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

    private static bool WithinStrip(Vector3 point, Vector3 a, Vector3 b, Vector3 c, Vector3 d, double radius)
        => InTriangle(point, a, b, c) || InTriangle(point, b, d, c)
            || NearSegment(point, a, b, radius) || NearSegment(point, b, d, radius)
            || NearSegment(point, d, c, radius) || NearSegment(point, c, a, radius);

    private static bool InTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        if (Cross(b - a, c - a) == 0) return false;
        double ab = Cross(b - a, p - a), bc = Cross(c - b, p - b), ca = Cross(a - c, p - c);
        return ab >= 0 && bc >= 0 && ca >= 0 || ab <= 0 && bc <= 0 && ca <= 0;
    }

    private static bool NearSegment(Vector3 p, Vector3 a, Vector3 b, double radius)
    {
        var step = Horizontal(b - a);
        var delta = Horizontal(p - a);
        double length = step.LengthSquared();
        double fraction = length == 0 ? 0 : Math.Clamp(Vector3.Dot(delta, step) / length, 0, 1);
        return (delta - step * (float)fraction).LengthSquared() <= radius * radius;
    }

    private static double Cross(Vector3 a, Vector3 b) => (double)a.X * b.Z - (double)a.Z * b.X;
}
