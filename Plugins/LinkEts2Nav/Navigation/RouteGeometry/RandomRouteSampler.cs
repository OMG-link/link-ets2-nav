using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal sealed record RandomRouteStep(ulong Owner, ulong From, ulong To, int Entry, int Exit,
    int Inputs, int Outputs, double Meters, Road? Road, PrefabLanePath? Lane)
{
    internal int? RoadSlot { get; init; }
    internal FerryPort? Station { get; init; }
    internal FerryRouteLeg? Transport { get; init; }
}

internal sealed record RandomRoute(ulong Start, ulong Goal, IReadOnlyList<RandomRouteStep> Steps)
{
    internal double Meters => Steps.Sum(step => step.Meters);
}

internal sealed record RandomRouteDraws(long CompanyStarts, long OrdinaryStarts, long CompanyGoals, long OrdinaryGoals,
    long SameNode, long Unreachable)
{
    public long Draws => CompanyStarts + OrdinaryStarts;
}

/// <summary>Samples independently from the native endpoint inventory and searches legal directed lane traversals.</summary>
internal sealed class RandomRouteSampler
{
    private readonly ulong[] company;
    private readonly ulong[] ordinary;
    private readonly RandomRouteStep[] steps;
    private readonly Dictionary<ulong, int[]> from;
    private readonly HashSet<ulong> destinations;
    private readonly Dictionary<ulong, Vector3> positions;
    private readonly double heuristicScale;
    private bool? hasRoute;
    private long companyStarts, ordinaryStarts, companyGoals, ordinaryGoals, sameNode, unreachable;

    internal IReadOnlyList<string> TransportIssues { get; }

    internal int CompanyNodes => company.Length;
    internal int OrdinaryNodes => ordinary.Length;
    internal bool IsCompany(ulong node) => Array.BinarySearch(company, node) >= 0;
    internal RandomRouteDraws Draws => new(companyStarts, ordinaryStarts, companyGoals, ordinaryGoals, sameNode, unreachable);

    internal RandomRouteSampler(NearbyMapSnapshot fullMap, GameDataManager data, CancellationToken token = default)
        : this(fullMap.Map, fullMap.Companies, Traversals(fullMap, data, token), token, fullMap.Ferries) { }

    internal RandomRouteSampler(TruckLib.ScsMap.Map map, CompanyPlaceIndex places,
        IEnumerable<RandomRouteStep> traversals, CancellationToken token = default, FerryJourneyIndex? transport = null)
    {
        var owned = places.Places.Select(place => place.PrefabUid).ToHashSet();
        var candidates = map.Nodes.Values.OfType<Node>().Where(node => Eligible(node, map))
            .DistinctBy(node => node.Uid).OrderBy(node => node.Uid).ToArray();
        bool Yard(Node node) => owned.Contains(node.BackwardItem!.Uid) || owned.Contains(node.ForwardItem!.Uid);
        company = candidates.Where(Yard).Select(node => node.Uid).ToArray();
        ordinary = candidates.Where(node => !Yard(node)).Select(node => node.Uid).ToArray();
        var land = traversals.ToArray();
        var issues = new List<string>(transport?.ConnectionIssues ?? []);
        steps = land.Concat(TransportTraversals(land, transport, issues, token)).OrderBy(step => step.From).ThenBy(step => step.Owner).ThenBy(step => step.To)
            .ThenBy(step => step.Entry).ThenBy(step => step.Exit).ToArray();
        TransportIssues = issues;
        from = steps.Select((step, index) => (step, index)).GroupBy(pair => pair.step.From)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.index).ToArray());
        destinations = steps.Select(step => step.To).ToHashSet();
        positions = steps.SelectMany(step => new[] { step.From, step.To }).Distinct()
            .Where(map.Nodes.ContainsKey).ToDictionary(uid => uid, uid => map.Nodes[uid].Position);
        // Use a lower bound even when a PPD lane cuts a corner between native node origins.
        heuristicScale = 1;
        foreach (var step in steps)
        {
            token.ThrowIfCancellationRequested();
            if (Distance(step.From, step.To) is > 0 and var straight)
                heuristicScale = Math.Min(heuristicScale, step.Meters / straight);
        }
        heuristicScale *= .999999;
    }

    private static bool Eligible(Node node, TruckLib.ScsMap.Map map)
    {
        bool Visible(ulong uid) => map.MapItems.GetValueOrDefault(uid) switch
        {
            Road road => road.ShowInUiMap,
            Prefab prefab => prefab.ShowInUiMap,
            _ => false
        };
        return node.BackwardItem is { } backward && node.ForwardItem is { } forward &&
            backward.Uid != forward.Uid && Visible(backward.Uid) && Visible(forward.Uid);
    }

    internal RandomRoute Next(Random random, CancellationToken token = default)
    {
        if (company.Length == 0 || ordinary.Length == 0)
            throw new InvalidOperationException($"Cannot sample 90% company / 10% ordinary endpoints: {company.Length} company and {ordinary.Length} ordinary nodes.");
        hasRoute ??= HasRouteBetweenCandidates(token);
        if (!hasRoute.Value) throw new InvalidOperationException("No eligible endpoint can reach a different eligible endpoint.");
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            var start = Draw(random, ref companyStarts, ref ordinaryStarts);
            var goal = Draw(random, ref companyGoals, ref ordinaryGoals);
            if (start == goal) sameNode++;
            else if (Find(start, goal, token) is { } route) return route;
            else unreachable++;
        }
    }

    private bool HasRouteBetweenCandidates(CancellationToken token)
    {
        var endpoints = company.Concat(ordinary).ToHashSet();
        // Most maps have two adjacent candidates, which avoids a graph-wide traversal.
        if (steps.Any(step => step.From != step.To && endpoints.Contains(step.From) && endpoints.Contains(step.To)))
            return true;
        var reached = new Dictionary<int, (ulong First, ulong? Second)>();
        var queue = new Queue<(int Index, ulong Start)>();
        void Offer(int index, ulong start)
        {
            if (!reached.TryGetValue(index, out var known)) reached[index] = (start, null);
            else if (known.First != start && known.Second is null) reached[index] = (known.First, start);
            else return;
            queue.Enqueue((index, start));
        }
        foreach (ulong start in endpoints)
            foreach (int first in From(start)) Offer(first, start);
        // Two distinct starts at a state suffice: any reachable endpoint differs from at least one of them.
        while (queue.TryDequeue(out var current))
        {
            token.ThrowIfCancellationRequested();
            var step = steps[current.Index];
            if (step.To != current.Start && endpoints.Contains(step.To)) return true;
            foreach (int next in From(step.To))
                if (Connects(step, steps[next])) Offer(next, current.Start);
        }
        return false;
    }

    private ulong Draw(Random random, ref long companyDraws, ref long ordinaryDraws)
    {
        if (random.Next(10) < 9)
        {
            companyDraws++;
            return company[random.Next(company.Length)];
        }
        ordinaryDraws++;
        return ordinary[random.Next(ordinary.Length)];
    }

    internal RandomRoute? Find(ulong start, ulong goal, CancellationToken token = default) =>
        destinations.Contains(goal) ? Search(start, goal, token) : null;

    private int[] From(ulong node) => from.GetValueOrDefault(node) ?? [];

    private RandomRoute? Search(ulong start, ulong goal, CancellationToken token)
    {
        var queue = new PriorityQueue<(int Index, double Cost), (double Bound, int Index)>();
        var reached = new Dictionary<int, (double Cost, int Previous)>();
        void Offer(int index, double cost, int previous)
        {
            if (reached.TryGetValue(index, out var prior) && prior.Cost <= cost) return;
            reached[index] = (cost, previous);
            queue.Enqueue((index, cost), (cost + heuristicScale * Distance(steps[index].To, goal), index));
        }
        foreach (int first in From(start)) Offer(first, steps[first].Meters, -1);
        while (queue.TryDequeue(out var current, out _))
        {
            token.ThrowIfCancellationRequested();
            if (reached[current.Index].Cost != current.Cost) continue;
            var step = steps[current.Index];
            if (step.To == goal)
            {
                var route = new List<RandomRouteStep>();
                for (int at = current.Index; at >= 0; at = reached[at].Previous) route.Add(steps[at]);
                route.Reverse();
                return new(start, goal, route);
            }
            foreach (int next in From(step.To))
                if (Connects(step, steps[next])) Offer(next, current.Cost + steps[next].Meters, current.Index);
        }
        return null;
    }

    private double Distance(ulong first, ulong second)
    {
        if (!positions.TryGetValue(first, out var a) || !positions.TryGetValue(second, out var b)) return 0;
        double x = (double)a.X - b.X, z = (double)a.Z - b.Z;
        return Math.Sqrt(x*x + z*z);
    }

    private static bool Connects(RandomRouteStep before, RandomRouteStep after)
    {
        if (before.To != after.From) return false;
        if (before.Transport is {} crossing)
            return after.Station?.ItemUid == crossing.Target.ItemUid && after.To == crossing.ExitUid;
        if (after.Transport is {} departure)
            return before.Station?.ItemUid == departure.Source.ItemUid && before.From == departure.EntranceUid;
        if (before.Owner == after.Owner) return false;
        if (before.Station is {} arrivalStation) return before.From == arrivalStation.NodeUid && after.Station is null;
        if (after.Station is {} departureStation) return after.To == departureStation.NodeUid;
        if (before.Lane is {} left && after.Lane is {} right)
            return LaneRouteConnections.Between(left, right, adjacent: true).Same;
        return true;
    }

    private static IEnumerable<RandomRouteStep> TransportTraversals(RandomRouteStep[] land, FerryJourneyIndex? index,
        List<string> issues, CancellationToken token)
    {
        if (index is null || index.DirectedLinks.Count == 0) yield break;
        var interfaces = index.Ports.SelectMany(port => port.Interfaces).ToHashSet();
        var incoming = land.Where(step => interfaces.Contains(step.To)).ToLookup(step => step.To);
        var outgoing = land.Where(step => interfaces.Contains(step.From)).ToLookup(step => step.From);
        var emittedPassages = new HashSet<(ulong Station, ulong From, ulong To)>();
        foreach (var (source, target) in index.DirectedLinks)
        {
            token.ThrowIfCancellationRequested();
            var entries = source.Interfaces.Where(uid => incoming[uid].Any(step => step.Owner != source.PrefabUid)
                && index.TryPortPassage(uid, source.NodeUid, out _)).Order().ToArray();
            var exits = target.Interfaces.Where(uid => outgoing[uid].Any(step => step.Owner != target.PrefabUid)
                && index.TryPortPassage(target.NodeUid, uid, out _)).Order().ToArray();
            double x = (double)source.Position.X - target.Position.X, z = (double)source.Position.Z - target.Position.Z;
            double meters = Math.Sqrt(x * x + z * z);
            if (entries.Length == 0 || exits.Length == 0 || !double.IsFinite(meters) || meters <= 0)
            {
                issues.Add($"{source.Id} -> {target.Id}: legal land entry, exit or positive station separation is missing");
                continue;
            }
            foreach (ulong entry in entries)
            {
                if (emittedPassages.Add((source.ItemUid, entry, source.NodeUid)))
                {
                    index.TryPortPassage(entry, source.NodeUid, out double length);
                    yield return new(source.PrefabUid, entry, source.NodeUid, 0, 0, 0, 0, length, null, null) { Station = source };
                }
                foreach (ulong exit in exits)
                {
                    if (emittedPassages.Add((target.ItemUid, target.NodeUid, exit)))
                    {
                        index.TryPortPassage(target.NodeUid, exit, out double length);
                        yield return new(target.PrefabUid, target.NodeUid, exit, 0, 0, 0, 0, length, null, null) { Station = target };
                    }
                    yield return new(source.ItemUid, source.NodeUid, target.NodeUid, 0, 0, 0, 0, meters, null, null)
                    { Transport = new(source, target, entry, exit, null) };
                }
            }
        }
    }

    private static IEnumerable<RandomRouteStep> Traversals(NearbyMapSnapshot map, GameDataManager data, CancellationToken token)
    {
        foreach (var road in map.Map.MapItems.Values.OfType<Road>())
        {
            token.ThrowIfCancellationRequested();
            if (road.GpsAvoid || road.Node is not Node || road.ForwardNode is not Node ||
                !float.IsFinite(road.Length) || road.Length <= 0) continue;
            foreach (var step in RoadTraversals(data.GetRoadNavigation(road)!))
                yield return step;
        }
        foreach (var group in map.PrefabPaths.SelectMany(edge => edge.LanePaths).GroupBy(lane => lane.PrefabUid))
        {
            token.ThrowIfCancellationRequested();
            var physical = data.GetPrefabInterfaceLanes(group.Key)
                ?? throw new NavigationContractException($"Prefab {group.Key:X16} has permitted passages but no native interface lanes.");
            foreach (var lane in group)
            {
                if (!double.IsFinite(lane.LengthMeters) || lane.LengthMeters <= 0) continue;
                if (!physical.Inputs.TryGetValue((lane.EntryNodeUid, lane.EntryLane), out var entry) ||
                    !physical.Outputs.TryGetValue((lane.ExitNodeUid, lane.ExitLane), out var exit))
                    throw new NavigationContractException($"Prefab {group.Key:X16} has a permitted passage with no native slot at {lane.EntryNodeUid:X16}:{lane.EntryLane} -> {lane.ExitNodeUid:X16}:{lane.ExitLane}.");
                yield return new(group.Key, lane.EntryNodeUid, lane.ExitNodeUid, entry.Order, exit.Order,
                    entry.Count, exit.Count, lane.LengthMeters, null, lane);
            }
        }
    }

    internal static IEnumerable<RandomRouteStep> RoadTraversals(RoadNavigationData navigation)
    {
        var road = navigation.Road;
        foreach (bool forward in new[] { true, false })
        {
            var direction = navigation.Direction(forward);
            int count = direction.LaneCount;
            if (navigation.ReferenceLaneSlot(forward) is not { } slot) continue;
            int order = navigation.LaneOrderForSlot(slot, count);
            var start = forward ? road.Node : road.ForwardNode;
            var end = forward ? road.ForwardNode : road.Node;
            yield return new(road.Uid, start.Uid, end.Uid, order, order, count, count, road.Length, road, null) { RoadSlot = slot };
        }
    }
}
