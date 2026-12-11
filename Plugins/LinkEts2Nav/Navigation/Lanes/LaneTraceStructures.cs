using LinkEts2Nav.Map;

namespace LinkEts2Nav.Core;

internal sealed record PendingRoundaboutBoundary(ulong NodeUid, MissingMapObjects Issue);

internal enum LaneTraceStructure { Ordinary, Special, PendingRoundabout }

/// <summary>Published component membership used only when a trace is about to enter it.</summary>
internal sealed class LaneTraceStructures
{
    internal static readonly LaneTraceStructures Empty = new(new HashSet<ulong>(), new HashSet<ulong>(),
        new Dictionary<ulong, RoundaboutStructure>(), new Dictionary<ulong, IReadOnlyList<PendingRoundaboutBoundary>>());

    private readonly IReadOnlySet<ulong> tolls, borders;
    private readonly IReadOnlyDictionary<ulong, RoundaboutStructure> rings;
    private readonly IReadOnlyDictionary<ulong, IReadOnlyList<PendingRoundaboutBoundary>> pending;

    internal LaneTraceStructures(IReadOnlySet<ulong> tolls, IReadOnlySet<ulong> borders,
        IReadOnlyDictionary<ulong, RoundaboutStructure> rings,
        IReadOnlyDictionary<ulong, IReadOnlyList<PendingRoundaboutBoundary>> pending)
    {
        this.tolls=tolls;this.borders=borders;this.rings=rings;this.pending=pending;
    }

    internal LaneTraceStructure At(RouteEdge edge, out MissingMapObjects? issue)
        => At(NativeLaneGraph.ComponentUid(edge), out issue);

    internal LaneTraceStructure At(ulong? component, out MissingMapObjects? issue)
    {
        issue=null;
        if(component is not ulong uid)return LaneTraceStructure.Ordinary;
        if(tolls.Contains(uid)||borders.Contains(uid)||rings.ContainsKey(uid))return LaneTraceStructure.Special;
        if(!pending.TryGetValue(uid,out var boundaries))return LaneTraceStructure.Ordinary;
        issue=new MissingMapObjects(boundaries.SelectMany(boundary=>boundary.Issue.Keys),
            $"Roundabout detection for component {uid:X16} needs native map objects at "
            +string.Join(", ",boundaries.Select(boundary=>$"{boundary.NodeUid:X16}").Distinct())+".")
            {QueryAnchor=boundaries[0].Issue.QueryAnchor};
        return LaneTraceStructure.PendingRoundabout;
    }
}
