using System.Numerics;
using System.Runtime.CompilerServices;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>Route guidance with live proof of the remaining path to a barrier.</summary>
internal sealed class TollApproachGuidance
{
    internal const string Source = "toll-approach";
    private sealed record Passage(int Visit, double Entry, double Exit, TollRoutePassage Graph);
    private sealed record Notice(string VisitKey, (ulong Prefab, ulong Entry) Entrance, NavigationManeuver Action);
    private readonly Dictionary<string, NavigationEventPlanner> speech = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<RouteComponent, Passage[]> plans = new();
    private IReadOnlyList<Notice> previousNotices = [];
    private TollGateMap? gates;
    private GuidanceSourcePlan? previous;

    public IReadOnlyList<NavigationManeuver> Update(GuidanceCoordinator guidance, GameDataSnapshot data,
        NavigationRouteState route, TollGateMap map, IReadOnlyList<RouteComponent> components,
        RouteComponent matched, double? along, Vector3 position, Vector3 heading,
        IReadOnlyList<NavigationManeuver>? precedingActions = null, double? initialBoundary = null)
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
                    && Math.Abs(prior.Action.DistanceMeters - candidate.Action.DistanceMeters) <= NavigationPrompts.MaximumPreviewDistanceMeters).Take(2).ToArray();
                if (matches.Length == 1) known = matches[0];
            }
            return known is null ? candidate : candidate with { Action = candidate.Action with { Id = known.Action.Id } };
        }).ToArray();
        var confirmed = notices.Select(notice => notice.Action).ToArray();
        if (confirmed.Length == 0)
        {
            Withdraw(guidance);
            return confirmed;
        }
        var actions = (precedingActions ?? []).Concat(confirmed).OrderBy(action => action.DistanceMeters).ToArray();
        var planning = new List<NavigationActionPlanning>();
        var sequences = confirmed.SelectMany(PlanSpeech).ToArray();
        var active = sequences.Select(sequence => sequence.Id).ToHashSet(StringComparer.Ordinal);
        var plan = new GuidanceSourcePlan(Source, data.SessionId, data.Route.Revision, 0, true,
            data.Vehicle!.ReceivedAt, sequences)
        {
            ActionPlanning = planning,
            ReplacedSequenceIds = previous?.Sequences.Select(sequence => sequence.Id).Where(id => !active.Contains(id)).ToArray() ?? []
        };
        guidance.Publish(plan);
        previous = plan;
        previousNotices = notices;
        return confirmed;

        IEnumerable<SpeechSequence> PlanSpeech(NavigationManeuver maneuver)
        {
            var predecessor = actions.LastOrDefault(action => action.DistanceMeters < maneuver.DistanceMeters
                && NavigationEventPlanner.IsNavigationAction(action) && !action.ExecutionOnly);
            double? boundary = predecessor?.EndDistanceMeters ?? initialBoundary;
            if (predecessor is { EndDistanceMeters: null } || boundary >= maneuver.DistanceMeters)
            {
                var reason = predecessor is { EndDistanceMeters: null }
                    ? NavigationBriefingReason.WaitingForPreviousExit : NavigationBriefingReason.PreviousExit;
                string eventId = maneuver.Id + "@0";
                planning.Add(new(eventId, eventId, maneuver.Kind, 0, maneuver.EntryDistanceMeters,
                    maneuver.DistanceMeters, maneuver.EndDistanceMeters, null, predecessor?.Id,
                    boundary, boundary is not null, reason, null, null));
                yield break;
            }

            if (!speech.TryGetValue(maneuver.Id, out var planner))
                speech.Add(maneuver.Id, planner = new(Source));
            // The gate is the origin of this visit's speech plan and preserves all stage IDs.
            double gate = maneuver.DistanceMeters;
            var plan = planner.Build(data.SessionId, data.Route.Revision, data.Vehicle!.ReceivedAt,
                -gate, [maneuver], true, false, false, guidance.Scheduler, initialBoundaryAlong: boundary - gate);
            planning.AddRange(plan.ActionPlanning.Select(action => action.Translate(gate)));
            foreach (var sequence in plan.Sequences)
            {
                var events = sequence.Events.Select(e => e with { AlongMeters = e.AlongMeters + gate }).ToArray();
                var triggers = sequence.Triggers.Select(t => t with
                {
                    AlongMeters = t.AlongMeters + gate,
                    Window = t.Window is {} window
                        ? new SpeechTriggerWindow(window.StartAlongMeters + gate, window.ShouldTrigger, window.StrictStart) : null
                }).ToArray();
                yield return new(sequence.Id, new RouteSpeechEnd(sequence.EndAlongMeters!.Value + gate), events, triggers, sequence.Ended);
            }
        }

        IEnumerable<Notice> Find(RouteComponent component, double? station)
        {
            int first = component.FirstLiveVisit(route.CurrentNodeIndex);
            foreach (var passage in plans.GetValue(component, candidate => Build(candidate, map)))
            {
                if (passage.Visit < first || station > passage.Exit) continue;
                double? remaining = station switch
                {
                    double at when at < passage.Entry => passage.Graph.FromEntryMeters + passage.Entry - at,
                    double at => passage.Graph.RemainingOnReference(at - passage.Entry, position, heading),
                    _ => passage.Graph.FromPosition(position, heading)
                };
                if (remaining is not > 0) continue;
                var edge = component[passage.Visit];
                long visit = route.FirstNodeOrdinal + component.SourceNodeIndices[passage.Visit];
                string id = FormattableString.Invariant($"toll:{passage.Graph.PrefabUid:X16}:{edge.StartNodeUid:X16}:{visit}:{route.ContinuityGeneration}");
                yield return new(id, (passage.Graph.PrefabUid, edge.StartNodeUid),
                    new(id, ManeuverKind.ApproachTollGate, remaining.Value, edge.Id, edge.Id)
                    { EntryDistanceMeters = passage.Entry - station, EndDistanceMeters = remaining });
            }
        }
    }

    public void Withdraw(GuidanceCoordinator guidance)
    {
        if (previous is not { } plan) return;
        guidance.Publish(plan with
        {
            Active = false, Sequences = [], ActionPlanning = [], ReplacedSequenceIds = plan.Sequences.Select(sequence => sequence.Id).ToArray()
        });
        previous = null;
        previousNotices = [];
    }

    public void Reset()
    {
        previous = null;
        previousNotices = [];
        speech.Clear();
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
