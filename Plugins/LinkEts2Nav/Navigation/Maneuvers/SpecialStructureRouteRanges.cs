using System.Globalization;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

internal readonly record struct SpecialStructureRouteRange(
    int StartVisitIndex, int EndVisitIndexExclusive, double StartMeters, double EndMeters, long EntryOrdinal)
{
    internal bool ContainsVisit(int visit) => visit >= StartVisitIndex && visit < EndVisitIndexExclusive;
}

/// <summary>Projects consecutive native passages of a special structure onto the unchanged SDK route.</summary>
internal static class SpecialStructureRouteRanges
{
    internal static IEnumerable<(T Structure, SpecialStructureRouteRange Range)> Find<T>(
        IReadOnlyList<RouteEdge> route, IReadOnlyList<int> sourceNodeIndices, long firstNodeOrdinal,
        IReadOnlyList<double> starts, Func<int,T?> owner, Func<T,int,bool> endsAt, int startVisit = 0, Func<T,T,bool>? sameStructure = null)
        where T : class
    {
        for (int first = startVisit; first < route.Count; first++)
        {
            var structure = owner(first);
            if (structure is null) continue;
            int last = first;
            while (last + 1 < route.Count && !endsAt(structure,last)
                && route[last].EndNodeUid == route[last + 1].StartNodeUid
                && owner(last + 1) is {} next && (sameStructure?.Invoke(structure,next) ?? Equals(structure,next)))
                last++;
            yield return (structure,new(first,last + 1,starts[first],starts[last + 1],firstNodeOrdinal + sourceNodeIndices[first]));
            first = last;
        }
    }

    internal static bool TryPrefabOwner(RouteEdge edge, out ulong uid)
        => ulong.TryParse(NativeLaneGraph.Prefab(edge),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uid);

    internal static long? PassageIdentity(IReadOnlyList<long> passages,int entryVisit)
        => entryVisit < passages.Count ? passages[entryVisit] : null;
}
