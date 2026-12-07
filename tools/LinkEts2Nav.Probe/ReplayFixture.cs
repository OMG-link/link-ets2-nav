using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Probe;

internal static class ReplayFixture
{
    public const int Schema = 1;
    public const string Ingress = "route-ingress";
    public const string Speed = "speed-limit";
    public static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
}

internal sealed record IngressReplaySample(long Frame, DateTimeOffset ReceivedAt, int Nodes);
internal sealed record IngressReplayFixture(int Schema, string Component, RouteNode[][] NodeLists, IngressReplaySample[] Samples);

internal sealed record ReplayLane(PrefabLanePath Metadata, IReadOnlyList<Vector3> Points)
{
    public IReadOnlyList<int> SegmentStarts { get; init; } = [];
    public static ReplayLane Capture(PrefabLanePath lane) => new(lane, SampledGeometry.Expand(lane.Points))
        { SegmentStarts = lane.SegmentStarts };
    public PrefabLanePath Restore() => Metadata with { Points = Points, RecordedSegmentStarts = SegmentStarts };
}

internal sealed record ReplayProjectionLane(ReplayLane Lane, double[]? Stations);

internal sealed record ReplaySignReference(IReadOnlyList<Vector3> Points, IReadOnlyList<int> SegmentStarts);

internal sealed record SpeedReplayEdge(string Id, ulong Start, ulong End, IReadOnlyList<Vector3> Points,
    IReadOnlyList<int> SegmentStarts, double? HalfWidth, ReplayLane? ObservedLane, ReplayProjectionLane[] ProjectionLanes,
    bool HasSignProjection, IReadOnlyList<ProjectedLimitSign> Signs, string? Country, bool CountryUncertain, string? SpeedClass, bool FixedSignStations = false, ReplaySignReference? Reference = null);

internal sealed record SpeedReplayPath(SpeedReplayEdge[] Edges, IReadOnlyList<LimitRegion> Regions,
    IReadOnlyDictionary<string, TruckSpeedLimit> Limits);

internal sealed record SpeedReplaySample(long Frame, Vector3 Position, Vector3 Heading, double? SdkKph,
    MonitoredCamera Camera, int Path, CameraSpeedStations? Stations = null);

internal sealed record SpeedReplayFixture(int Schema, string Component, string ResourceId, string GameBuild,
    SpeedReplayPath[] Paths, SpeedReplaySample[] Samples);
