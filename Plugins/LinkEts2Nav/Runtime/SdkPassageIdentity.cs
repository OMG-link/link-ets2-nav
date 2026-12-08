using LinkEts2Nav.Core;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>Identifies occurrences in the stable SDK route, including repeated directed components.</summary>
internal sealed class SdkPassageIdentity
{
    private readonly Dictionary<(long Ordinal, NativeRoadKey Road), long> known = [];
    private RouteComponent? component;
    private IReadOnlyList<long> identities = [];
    private long firstOrdinal, continuity = -1, nextId;
    private int lastVisit;

    internal IReadOnlyList<long> Update(RouteComponent route, int visit, NavigationRouteState sdk)
    {
        if (ReferenceEquals(component, route) && firstOrdinal == sdk.FirstNodeOrdinal && continuity == sdk.ContinuityGeneration)
        {
            lastVisit = visit;
            return identities;
        }

        if (continuity != sdk.ContinuityGeneration)
        {
            known.Clear();
            if (component is { } previous)
            {
                var road = NativeRoadKey.Of(route[visit]);
                var matches = Enumerable.Range(lastVisit, previous.Count - lastVisit)
                    .Where(i => NativeRoadKey.Of(previous[i]) == road).Take(2).ToArray();
                if (matches.Length == 1)
                {
                    // A reroute can still keep the same upcoming passages before the fork.
                    // Extend the proven overlap from the current directed passage.
                    for (int i = visit, j = matches[0]; i < route.Count && j < previous.Count; i++, j++)
                    {
                        var current = NativeRoadKey.Of(route[i]);
                        if (current != NativeRoadKey.Of(previous[j])) break;
                        known[(sdk.FirstNodeOrdinal + route.SourceNodeRanges[i].Start, current)] = identities[j];
                    }
                }
            }
        }

        var assigned = new long[route.Count];
        for (int i = 0; i < route.Count; i++)
        {
            var key = (sdk.FirstNodeOrdinal + route.SourceNodeRanges[i].Start, NativeRoadKey.Of(route[i]));
            if (!known.TryGetValue(key, out long id)) known.Add(key, id = ++nextId);
            assigned[i] = id;
        }
        component = route;
        identities = assigned;
        firstOrdinal = sdk.FirstNodeOrdinal;
        continuity = sdk.ContinuityGeneration;
        lastVisit = visit;
        return assigned;
    }

    internal void Reset()
    {
        known.Clear();
        component = null;
        identities = [];
        continuity = -1;
    }
}
