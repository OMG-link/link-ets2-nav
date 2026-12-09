using System.Numerics;

namespace LinkEts2Nav.Core;

/// <summary>Route mileage counts actual edge segments, never artificial links across a shared interface.</summary>
public static class RouteGeometry
{
    internal static double[] Stations(IReadOnlyList<RouteEdge> route)
    {
        ArgumentNullException.ThrowIfNull(route);
        var starts=new double[route.Count+1];
        for(int visit=0;visit<route.Count;visit++)starts[visit+1]=starts[visit]+Length(route[visit]);
        return starts;
    }

    public static double Length(RouteEdge edge)
    {
        if (edge.Points is SampledGeometry geometry && edge.SegmentStarts.SequenceEqual(geometry.SegmentStarts))
            return geometry.Length;
        var points = SampledGeometry.Expand(edge.Points);
        double length = 0;
        int seam = 0;
        for (int i = 1; i < points.Count; i++)
        {
            if (AtSeam(edge.SegmentStarts, i, ref seam)) continue;
            length += SegmentLength(points[i - 1], points[i]);
        }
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
        var points = SampledGeometry.Expand(reference.Points);
        int seam = 0;
        for (int i = 1; i < points.Count; i++)
        {
            if (AtSeam(reference.SegmentStarts, i, ref seam)) continue;
            var a = points[i - 1];
            var b = points[i];
            double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y, dz = (double)b.Z - a.Z;
            double length = SegmentLength(a, b);
            if (length == 0) continue;
            double x = (double)position.X - a.X, y = (double)position.Y - a.Y, z = (double)position.Z - a.Z;
            double fraction = Fraction(dx, dy, dz, x, y, z);
            double errorX = x - fraction * dx;
            double errorY = y - fraction * dy;
            double errorZ = z - fraction * dz;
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

    internal static bool AtSeam(IReadOnlyList<int> starts, int index, ref int next)
    {
        while (next < starts.Count && starts[next] < index) next++;
        if (next == starts.Count || starts[next] != index) return false;
        next++;
        return true;
    }

    internal static double StationAt(RouteEdge edge, int segment, double fraction)
    {
        var points = SampledGeometry.Expand(edge.Points);
        double along = 0;
        int seam = 0;
        for (int i = 1; i <= segment; i++)
            if (!AtSeam(edge.SegmentStarts, i, ref seam)) along += SegmentLength(points[i - 1], points[i]);
        return AtSeam(edge.SegmentStarts, segment + 1, ref seam)
            ? along : along + fraction * SegmentLength(points[segment], points[segment + 1]);
    }

    internal static double ProjectFraction(Vector3 point, Vector3 a, Vector3 b)
        => Fraction((double)b.X - a.X, (double)b.Y - a.Y, (double)b.Z - a.Z,
            (double)point.X - a.X, (double)point.Y - a.Y, (double)point.Z - a.Z);

    private static double Fraction(double dx, double dy, double dz, double x, double y, double z)
        => Math.Clamp((x * dx + y * dy + z * dz) / (dx * dx + dy * dy + dz * dz), 0, 1);

    internal static double SegmentLength(Vector3 a, Vector3 b)
    {
        double x = (double)b.X - a.X, y = (double)b.Y - a.Y, z = (double)b.Z - a.Z;
        return Math.Sqrt(x * x + y * y + z * z);
    }
}
