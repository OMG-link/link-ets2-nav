using System.Collections;
using System.Numerics;

namespace LinkEts2Nav.Core;

/// <summary>A definition of uniformly sampled native curves in travel order.</summary>
public abstract class SampledGeometry : IReadOnlyList<Vector3>
{
    public abstract int Count { get; }
    public abstract Vector3 this[int index] { get; }
    public virtual IReadOnlyList<int> SegmentStarts => [];
    public abstract double Length { get; }
    internal abstract (Vector3 Minimum, Vector3 Maximum) Bounds { get; }

    public virtual Vector3[] ToArray()
    {
        var points = new Vector3[Count];
        for (int i = 0; i < points.Length; i++) points[i] = this[i];
        return points;
    }

    public Vector3 PositionAtProgress(float progress)
    {
        if (!float.IsFinite(progress) || progress < 0 || progress > 1)
            throw new ArgumentOutOfRangeException(nameof(progress));
        if (progress == 0) return this[0];
        if (progress == 1) return this[Count - 1];
        return AtStation(progress * Length);
    }

    protected virtual Vector3 AtStation(double station)
        => new LanePolyline(ToArray(), SegmentStarts).At(station);

    public virtual IEnumerator<Vector3> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal static IReadOnlyList<Vector3> Expand(IReadOnlyList<Vector3> points)
        => points is SampledGeometry geometry ? geometry.ToArray() : points;
}

/// <summary>Uniform parameter sampling of one native curve, with no retained coordinates.</summary>
internal sealed class UniformCurveGeometry(int intervals, Func<int, Vector3> sample, Func<Vector3[]>? expand = null) : SampledGeometry
{
    private double length = double.NaN;
    private Vector3 minimum;
    private Vector3 maximum;

    public override int Count => intervals + 1;
    public override Vector3 this[int index] => (uint)index < (uint)Count
        ? sample(index) : throw new ArgumentOutOfRangeException(nameof(index));

    public override Vector3[] ToArray() => expand is null ? base.ToArray() : expand();
    public override double Length
    {
        get
        {
            double measured = Volatile.Read(ref length);
            return double.IsNaN(measured) ? Measure(this) : measured;
        }
    }
    internal override (Vector3 Minimum, Vector3 Maximum) Bounds
    {
        get { _ = Length; return (minimum, maximum); }
    }

    internal double Measure(IReadOnlyList<Vector3> points)
    {
        lock (this)
        {
            if (!double.IsNaN(length)) return length;
            double measured = 0;
            var previous = points[0];
            minimum = maximum = previous;
            for (int i = 1; i < points.Count; i++)
            {
                var next = points[i];
                measured += RouteGeometry.SegmentLength(previous, next);
                minimum = Vector3.Min(minimum, next);
                maximum = Vector3.Max(maximum, next);
                previous = next;
            }
            Volatile.Write(ref length, measured);
            return measured;
        }
    }
}

internal sealed class CurveChainGeometry : SampledGeometry
{
    private readonly IReadOnlyList<SampledGeometry> curves;
    private readonly int[] starts;
    private readonly double[] stations;
    private readonly (Vector3 Minimum, Vector3 Maximum) bounds;

    internal CurveChainGeometry(IReadOnlyList<SampledGeometry> curves)
    {
        this.curves = curves;
        starts = new int[curves.Count + 1];
        stations = new double[curves.Count + 1];
        bounds = curves[0].Bounds;
        for (int i = 0; i < curves.Count; i++)
        {
            var curve = curves[i];
            starts[i + 1] = starts[i] + curve.Count;
            stations[i + 1] = stations[i] + curve.Length;
            var (minimum, maximum) = curve.Bounds;
            bounds = (Vector3.Min(bounds.Minimum, minimum), Vector3.Max(bounds.Maximum, maximum));
        }
        SegmentStarts = new ArraySegment<int>(starts, 1, curves.Count - 1);
        CurveStarts = new ArraySegment<int>(starts, 0, curves.Count);
    }

    internal IReadOnlyList<int> CurveStarts { get; }
    internal SampledGeometry Curve(int index) => curves[index];
    internal double CurveStation(int index) => stations[index];
    public override IReadOnlyList<int> SegmentStarts { get; }
    public override int Count => starts[^1];
    public override double Length => stations[^1];
    internal override (Vector3 Minimum, Vector3 Maximum) Bounds => bounds;
    public override Vector3 this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            int curve = Array.BinarySearch(starts, index);
            if (curve < 0) curve = ~curve - 1;
            return curves[curve][index - starts[curve]];
        }
    }

    public override Vector3[] ToArray()
    {
        var points = new Vector3[Count];
        for (int c = 0; c < curves.Count; c++)
            for (int i = 0; i < curves[c].Count; i++)
                points[starts[c] + i] = curves[c][i];
        return points;
    }

    public override IEnumerator<Vector3> GetEnumerator()
    {
        foreach (var curve in curves)
            foreach (var point in curve)
                yield return point;
    }

    protected override Vector3 AtStation(double station)
    {
        int low = 0, high = curves.Count;
        while (low + 1 < high)
        {
            int middle = low + (high - low) / 2;
            if (stations[middle] <= station) low = middle;
            else high = middle;
        }
        var curve = curves[low];
        return new LanePolyline(curve.ToArray()).At(station - stations[low]);
    }
}

internal sealed class ReversedGeometry(SampledGeometry source) : SampledGeometry
{
    public override int Count => source.Count;
    public override Vector3 this[int index] => source[Count - 1 - index];
    public override double Length => source.Length;
    internal override (Vector3 Minimum, Vector3 Maximum) Bounds => source.Bounds;
    public override IReadOnlyList<int> SegmentStarts { get; } =
        source.SegmentStarts.Reverse().Select(index => source.Count - index).ToArray();

    public override Vector3[] ToArray()
    {
        var points = source.ToArray();
        Array.Reverse(points);
        return points;
    }
}
