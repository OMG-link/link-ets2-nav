using System.Collections;
using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

public readonly record struct RoadLaneRange(double Minimum, double Maximum);

/// <summary>Lane geometry in the native road's fixed Node-to-ForwardNode coordinates.</summary>
public readonly struct DirectedRoad
{
    internal DirectedRoad(string? speedClass, SampledGeometry points, double[] offsets, bool?[] playerAccess, RoadLaneRange? range,
        RoadLaneSource laneSource, bool offsetFallback)
    {
        SpeedClass = speedClass;
        Geometry = points;
        LaneCenterOffsets = Array.AsReadOnly(offsets);
        LanePlayerAccess = Array.AsReadOnly(playerAccess);
        Range = range;
        LaneSource = laneSource;
        OffsetFallback = offsetFallback;
    }

    public string? SpeedClass { get; }
    public SampledGeometry Geometry { get; }
    public IReadOnlyList<Vector3> Points => Geometry;
    public IReadOnlyList<double> LaneCenterOffsets { get; }
    /// <summary>Player permission indexed by the same native lane slot as the center offsets.</summary>
    internal IReadOnlyList<bool?> LanePlayerAccess { get; }
    public int LaneCount => LaneCenterOffsets.Count;
    public RoadLaneRange? Range { get; }
    internal RoadLaneSource LaneSource { get; }
    internal bool OffsetFallback { get; }
}

internal enum RoadLaneSource { Base, TemplateVariant, UndeclaredVariant, SpeedClassCompatibility, ModelMismatch }

/// <summary>Shared navigation data for one native road.</summary>
public sealed class RoadNavigationData
{
    private readonly Lazy<MapQueryResult<string>> country;
    private readonly RouteEdge forwardEdge;
    private readonly RouteEdge backwardEdge;

    internal RoadNavigationData(Road road, SampledGeometry points, double laneWidth, DirectedRoad forward,
        DirectedRoad backward, Func<MapQueryResult<string>> country, bool singleTrack)
    {
        Road = road;
        Geometry = points;
        LaneWidth = laneWidth;
        Forward = forward;
        Backward = backward;
        this.country = new(country);
        SingleTrack = singleTrack;
        forwardEdge = CreateEdge(true);
        backwardEdge = CreateEdge(false);
        SpeedContext = RoadSpeedContext.From(this);
    }

    public Road Road { get; }
    public string? Country => QueryCountry().Value;
    public SampledGeometry Geometry { get; }
    public IReadOnlyList<Vector3> Points => Geometry;
    public double LaneWidth { get; }
    public DirectedRoad Forward { get; }
    public DirectedRoad Backward { get; }
    internal bool SingleTrack { get; }
    internal RoadSpeedContext SpeedContext { get; }
    internal MapQueryResult<string> QueryCountry() => country.Value;
    internal DirectedRoad Direction(bool forward) => forward ? Forward : Backward;
    internal int LaneOrderForSlot(int slot, int laneCount) => Road.LeftHandTraffic ? laneCount - 1 - slot : slot;
    internal int? ReferenceLaneSlot(bool forward)
    {
        var direction = Direction(forward);
        for (int slot = 0; slot < direction.LaneCount; slot++)
            if (direction.LanePlayerAccess[slot] != false)
                return slot;
        return null;
    }
    internal double? ReferenceHalfWidth => Forward.LaneCount + Backward.LaneCount == 0 ? null : Math.Max(
        Extent(Forward.Range), Extent(Backward.Range));

    internal RouteEdge Edge(bool forward) => forward ? forwardEdge : backwardEdge;

    private RouteEdge CreateEdge(bool forward) => new(Road.Uid.ToString("X16"),
        forward ? Road.Node.Uid : Road.ForwardNode.Uid, forward ? Road.ForwardNode.Uid : Road.Node.Uid,
        Direction(forward).Points) { RoadType = Road.RoadType.ToString(), ReferenceHalfWidthMeters = ReferenceHalfWidth };

    private static double Extent(RoadLaneRange? range)
        => range is {} value ? Math.Max(Math.Abs(value.Minimum), Math.Abs(value.Maximum)) : 0;
}

internal sealed class ReversePointView(IReadOnlyList<Vector3> points) : IReadOnlyList<Vector3>
{
    public int Count => points.Count;
    public Vector3 this[int index] => (uint)index < (uint)Count
        ? points[Count - 1 - index] : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<Vector3> GetEnumerator()
    {
        for (int i = Count - 1; i >= 0; i--) yield return points[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed record PrefabNavigationData(
    IReadOnlyDictionary<(ulong Entry, ulong Exit), RouteEdge> Passages,
    NativeLaneGeometry? Geometry, IReadOnlyList<FreeNavigationArea> FreeNavigationAreas);
