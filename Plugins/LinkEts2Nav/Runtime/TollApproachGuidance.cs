using System.Numerics;
using System.Runtime.CompilerServices;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>One preview for each route visit, with live proof of the remaining path to a barrier.</summary>
internal sealed class TollApproachGuidance
{
    internal const string Source = "toll-approach";
    internal const int PreviewMeters = 500;
    private sealed record Passage(int Visit, double Entry, double Exit, TollRoutePassage Graph);
    private sealed record Notice(string VisitKey, (ulong Prefab, ulong Entry) Entrance, NavigationManeuver Action);
    private readonly ConditionalWeakTable<RouteComponent, Passage[]> plans = new();
    private IReadOnlyList<Notice> previousNotices = [];
    private TollGateMap? gates;
    private GuidanceSourcePlan? previous;

    public IReadOnlyList<NavigationManeuver> Update(GuidanceCoordinator guidance, GameDataSnapshot data,
        NavigationRouteState route, TollGateMap map, IReadOnlyList<RouteComponent> components,
        RouteComponent matched, double? along, Vector3 position, Vector3 heading)
    {
        if (!ReferenceEquals(gates, map))
        {
            gates = map;
            plans.Clear();
        }
        if (!map.HasGates)
        {
            Withdraw(guidance);
            return [];
        }
        var candidates = along.HasValue
            ? Find(matched, along).ToArray()
            : components.SelectMany(component => Find(component, null)).Take(2).ToArray();
        if (along is null && candidates.Length > 1) candidates = [];
        var notices = candidates.Select(candidate =>
        {
            var known = previousNotices.FirstOrDefault(prior => prior.VisitKey == candidate.VisitKey);
            // A reroute can renumber SDK visits while leaving the same approaching gate in place.
            if (known is null && candidates.Count(other => other.Entrance == candidate.Entrance) == 1)
            {
                var matches = previousNotices.Where(prior => prior.Entrance == candidate.Entrance
                    && Math.Abs(prior.Action.DistanceMeters - candidate.Action.DistanceMeters) <= PreviewMeters).Take(2).ToArray();
                if (matches.Length == 1) known = matches[0];
            }
            return known is null ? candidate : candidate with { Action = candidate.Action with { Id = known.Action.Id } };
        }).ToArray();
        var confirmed = notices.Select(notice => notice.Action).ToArray();
        var sequences = confirmed.Select(maneuver => new SpeechSequence(maneuver.Id,
            new RouteSpeechEnd(maneuver.DistanceMeters),
            [new(maneuver.Id, maneuver.DistanceMeters, NavigationPrompts.TollApproachText)],
            [new(maneuver.Id + ":preview", maneuver.Id, SpeechTriggerKind.Advance,
                maneuver.DistanceMeters - PreviewMeters, NavigationPrompts.TollApproachText)])).ToArray();
        if (sequences.Length == 0)
        {
            Withdraw(guidance);
            return confirmed;
        }
        var active = sequences.Select(sequence => sequence.Id).ToHashSet(StringComparer.Ordinal);
        var plan = new GuidanceSourcePlan(Source, data.SessionId, data.Route.Revision, 0, true,
            data.Vehicle!.ReceivedAt, sequences)
        {
            ReplacedSequenceIds = previous?.Sequences.Select(sequence => sequence.Id).Where(id => !active.Contains(id)).ToArray() ?? []
        };
        guidance.Publish(plan);
        previous = plan;
        previousNotices = notices;
        return confirmed;

        IEnumerable<Notice> Find(RouteComponent component, double? station)
        {
            int first = component.FirstLiveVisit(route.CurrentNodeIndex);
            foreach (var passage in plans.GetValue(component, candidate => Build(candidate, map)))
            {
                if (passage.Visit < first || station > passage.Exit) continue;
                double? remaining = station is {} at && at < passage.Entry
                    ? passage.Graph.FromEntryMeters + passage.Entry - at
                    : passage.Graph.FromPosition(position, heading);
                if (remaining is not > 0) continue;
                var edge = component[passage.Visit];
                long visit = route.FirstNodeOrdinal + component.SourceNodeIndices[passage.Visit];
                string id = FormattableString.Invariant($"toll:{passage.Graph.PrefabUid:X16}:{edge.StartNodeUid:X16}:{visit}:{route.ContinuityGeneration}");
                yield return new(id, (passage.Graph.PrefabUid, edge.StartNodeUid),
                    new(id, ManeuverKind.ApproachTollGate, remaining.Value, edge.Id, edge.Id)
                    { EndDistanceMeters = remaining, Instruction = NavigationPrompts.Action(ManeuverKind.ApproachTollGate) });
            }
        }
    }

    public void Withdraw(GuidanceCoordinator guidance)
    {
        if (previous is not { } plan) return;
        guidance.Publish(plan with
        {
            Active = false, Sequences = [], ReplacedSequenceIds = plan.Sequences.Select(sequence => sequence.Id).ToArray()
        });
        previous = null;
        previousNotices = [];
    }

    public void Reset()
    {
        previous = null;
        previousNotices = [];
        gates = null;
        plans.Clear();
    }

    private static Passage[] Build(RouteComponent component, TollGateMap map)
    {
        var result = new List<Passage>();
        double offset = 0;
        for (int visit = 0; visit < component.Count; visit++)
        {
            var edge = component[visit];
            double end = offset + RouteGeometry.Length(edge);
            if (TollRoutePassage.Build(edge, map) is {} passage)
                result.Add(new(visit, offset, end, passage));
            offset = end;
        }
        return result.ToArray();
    }
}
