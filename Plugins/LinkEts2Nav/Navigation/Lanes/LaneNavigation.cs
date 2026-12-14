using System.Numerics;
using System.Text.Json.Serialization;
using LinkEts2Nav.Map;
namespace LinkEts2Nav.Core;

public enum LaneBlinker { NoBlinker=0, NoBlinkerForced=1, Right=2, Left=4 }

/// <summary>One explicit PPD chain. Slot numbers are native; orders run left-to-right in travel direction.</summary>
public sealed record PrefabLanePath(ulong PrefabUid,ulong EntryNodeUid,ulong ExitNodeUid,
    int EntryLane,int ExitLane,int EntryOrder,int ExitOrder,int EntryLaneCount,int ExitLaneCount,
    IReadOnlyList<int> CurveIndices,[property:JsonIgnore] IReadOnlyList<Vector3> Points,double LengthMeters)
{
    /// <summary>Shared player-permitted native curve graph for local continuity tools.</summary>
    [JsonIgnore]
    public NativeLaneGeometry? NativeGeometry {get;init;}
    internal NativeLaneSeamIndex? LaneSeams { get; init; }
    internal bool ReverseSeams { get; init; }
    internal NativeLaneIdentityTrace? TraceIdentity { get; init; }
    internal NativeLaneIdentityTrace? UpstreamSourceStop { get; init; }
    public IReadOnlyList<int> CurveStartPointIndices { get; init; } = [];
    [JsonIgnore]
    public SampledGeometry? Geometry => Points as SampledGeometry;
    [JsonIgnore]
    internal IReadOnlyList<int> RecordedSegmentStarts { get; init; } = [];
    [JsonIgnore]
    internal IReadOnlyList<int> SegmentStarts => Geometry?.SegmentStarts ?? RecordedSegmentStarts;
    /// <summary>Native lamp command for each incoming PPD curve, aligned with CurveIndices.</summary>
    public IReadOnlyList<LaneBlinker> CurveBlinkers { get; init; } = [];
    /// <summary>Effective lamp after this lane's native divergence, verified across all native alternatives.</summary>
    public ForkSignal? NativeBranchSignal { get; init; }
}
/// <summary>A selected lane belongs to one exact visit in the unchanged SDK route.</summary>
public sealed record LaneRouteSection(string EdgeId,PrefabLanePath Path,int SourceVisitIndex);
public sealed record LaneNavigationPlan(IReadOnlyList<LaneRouteSection> Sections);
