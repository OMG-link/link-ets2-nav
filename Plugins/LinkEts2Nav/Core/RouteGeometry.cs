using System.Numerics;

namespace LinkEts2Nav.Core;

/// <summary>Route mileage counts actual edge segments, never artificial links across a shared interface.</summary>
public static class RouteGeometry
{
    public static double Length(RouteEdge edge)
    {
        double length = 0;
        for (int i = 1; i < edge.Points.Count; i++)
            if (!edge.SegmentStarts.Contains(i)) length += Vector3.Distance(edge.Points[i - 1], edge.Points[i]);
        return length;
    }

    internal static double? ProjectStation(IReadOnlyList<RouteEdge> references, int visit, Vector3 position)
    {
        if ((uint)visit >= (uint)references.Count) return null;
        double prefix = 0;
        for (int i = 0; i < visit; i++)
        {
            if (references[i].EndNodeUid != references[i + 1].StartNodeUid) return null;
            prefix += Length(references[i]);
        }

        return ProjectOnEdge(references[visit], position) is { } point ? prefix + point.Along : null;
    }

    internal static (double Along, int Segment, double Fraction)? ProjectOnEdge(RouteEdge reference, Vector3 position)
    {
        double along = 0;
        (double Along, int Segment, double Fraction)? best = null;
        double bestError = double.PositiveInfinity;
        for (int i = 1; i < reference.Points.Count; i++)
        {
            if (reference.SegmentStarts.Contains(i)) continue;
            var a = reference.Points[i - 1];
            var b = reference.Points[i];
            var delta = b - a;
            float length = Vector3.Distance(a, b);
            if (length == 0) continue;
            var relative = position - a;
            double fraction = Math.Clamp(Dot(relative, delta) / Dot(delta, delta), 0, 1);
            double errorX = relative.X - fraction * delta.X;
            double errorY = relative.Y - fraction * delta.Y;
            double errorZ = relative.Z - fraction * delta.Z;
            double error = errorX * errorX + errorY * errorY + errorZ * errorZ;
            if (error < bestError)
            {
                best = (along + fraction * length, i - 1, fraction);
                bestError = error;
            }
            along += length;
        }
        return best;
    }

    internal static double StationAt(RouteEdge edge, int segment, double fraction)
    {
        double along = 0;
        for (int i = 1; i <= segment; i++)
            if (!edge.SegmentStarts.Contains(i)) along += Vector3.Distance(edge.Points[i - 1], edge.Points[i]);
        return along + fraction * Vector3.Distance(edge.Points[segment], edge.Points[segment + 1]);
    }

    private static double Dot(Vector3 a, Vector3 b)
        => (double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z;
}
