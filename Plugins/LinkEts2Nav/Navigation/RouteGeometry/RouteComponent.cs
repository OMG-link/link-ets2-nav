using System.Collections;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Map;

/// <summary>Read-only geometry and its visit ranges in one full SDK route.</summary>
public sealed class RouteComponent : IReadOnlyList<RouteEdge>
{
    private readonly RouteEdge[] edges;
    private readonly int sourceNodeCount;
    public IReadOnlyList<(int Start, int End)> SourceNodeRanges { get; }
    public IReadOnlyList<int> SourceNodeIndices { get; }
    public int Count => edges.Length;
    public RouteEdge this[int index] => edges[index];

    internal static RouteComponent Empty { get; } = new([], [], 0);

    internal RouteComponent(List<RouteEdge> edges, List<(int Start, int End)> ranges, int sourceNodeCount)
    {
        this.edges = edges.ToArray();
        this.sourceNodeCount = sourceNodeCount;
        SourceNodeRanges = Array.AsReadOnly(ranges.ToArray());
        SourceNodeIndices = Array.AsReadOnly(ranges.Select(range => range.Start).ToArray());
    }

    private RouteComponent(RouteComponent source, RouteEdge[] references)
    {
        edges = references;
        sourceNodeCount = source.sourceNodeCount;
        SourceNodeRanges = source.SourceNodeRanges;
        SourceNodeIndices = source.SourceNodeIndices;
    }

    internal RouteComponent WithReferences(Func<RouteEdge,RouteEdge> reference)
        => new(this,edges.Select(reference).ToArray());

    internal RouteComponent WithReferences(Func<RouteEdge,int,RouteEdge> reference)
        => new(this,edges.Select(reference).ToArray());

    /// <summary>Excludes consumed visits while retaining their geometry and mileage.</summary>
    public int FirstLiveVisit(int currentNodeIndex)
    {
        if (Count == 0) return 0;
#if DEBUG
        if (currentNodeIndex < 0 || currentNodeIndex >= sourceNodeCount)
            throw new NavigationContractException("The progress index must belong to the full ingress route.");
#endif
        for (int i = 0; i < Count; i++)
        {
            var end = SourceNodeRanges[i].End;
            if (end < currentNodeIndex) continue;
            return end == currentNodeIndex && i + 1 < Count && this[i].ReturnsToEntry && this[i + 1].Id == this[i].Id
                ? i + 1 : i;
        }
        return Count;
    }

    public IEnumerator<RouteEdge> GetEnumerator() => ((IEnumerable<RouteEdge>)edges).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
