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
    private sealed record Notice(long Ordinal, RouteEdge Reference, double GateStation, NavigationManeuver Action);
    private sealed record TrackedNotice(Notice Notice, IReadOnlyList<SpeechSequence> Sequences);
    private readonly Dictionary<string, NavigationEventPlanner> speech = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<RouteComponent, Passage[]> plans = new();
    private readonly Dictionary<string, TrackedNotice> tracked = new(StringComparer.Ordinal);
    private TollGateMap? gates;
    private long? continuity;

    public IReadOnlyList<NavigationManeuver> Update(GuidanceCoordinator guidance, GameDataSnapshot data,
        NavigationRouteState route, TollGateMap map, RouteReferenceProjection player, Vector3 heading,
        IReadOnlyList<NavigationManeuver>? precedingActions = null, double? initialBoundary = null,
        Action<MapQueryIssue>? reportMapIssue = null)
    {
        if (continuity != route.ContinuityGeneration)
        {
            Reset();
            continuity = route.ContinuityGeneration;
        }
        if (!ReferenceEquals(gates, map))
        {
            gates = map;
            plans.Clear();
        }
        var component = player.Structure.Route as RouteComponent
            ?? throw new NavigationContractException("Toll guidance requires a confirmed SDK route passage.");
        long playerOrdinal = VisitOrdinal(player.Visit);
        var notices = Find().ToArray();
        var confirmed = notices.Select(notice => notice.Action).ToArray();
        var actions = (precedingActions ?? []).Concat(confirmed).OrderBy(action => action.DistanceMeters).ToArray();
        var planning = new List<NavigationActionPlanning>();
        var sequences = new List<SpeechSequence>();
        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var notice in notices)
        {
            var active = PlanSpeech(notice.Action).ToArray();
            if (active.Length > 0)
            {
                tracked[notice.Action.Id] = new(notice,active);
                sequences.AddRange(active);
            }
            else if (tracked.TryGetValue(notice.Action.Id,out var prior))
                tracked[notice.Action.Id] = prior with {Notice=notice};
            current.Add(notice.Action.Id);
        }
        foreach (var (id, prior) in tracked.ToArray())
        {
            if (current.Contains(id) || !Passed(prior.Notice)) continue;
            foreach (var series in prior.Sequences)
                sequences.Add(new(series.Id,series.End,series.Events,[],ended:true));
            tracked.Remove(id);
            speech.Remove(id);
        }
        if (confirmed.Length == 0 && sequences.Count == 0)
            guidance.Suspend(Source);
        else
            guidance.Publish(new(Source,data.SessionId,data.Route.Revision,0,true,data.Vehicle!.ReceivedAt,sequences)
                {ActionPlanning=planning});
        return confirmed;

        long VisitOrdinal(int visit) => route.FirstNodeOrdinal + component.SourceNodeIndices[visit];

        bool Passed(Notice notice)
        {
            if (playerOrdinal != notice.Ordinal) return playerOrdinal > notice.Ordinal;
            var reference = component[player.Visit];
            // A station can only be compared to progress on the same directed reference.
            return NativeRoadKey.Of(reference) == NativeRoadKey.Of(notice.Reference)
                && (ReferenceEquals(reference.Points,notice.Reference.Points)
                    || reference.Points.SequenceEqual(notice.Reference.Points))
                && reference.SegmentStarts.SequenceEqual(notice.Reference.SegmentStarts)
                && player.SegmentAlong > notice.GateStation + .0001;
        }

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

        IEnumerable<Notice> Find()
        {
            if (!map.HasGates && !map.HasDependencies) yield break;
            foreach (var passage in plans.GetValue(component, candidate => Build(candidate,map,reportMapIssue)))
            {
                if (passage.Visit < player.Visit || player.Along > passage.Exit) continue;
                double? remaining = passage.Visit > player.Visit
                    ? passage.Graph.FromEntryMeters + passage.Entry - player.Along
                    : passage.Graph.RemainingOnReference(player.SegmentAlong, player.VehiclePosition, heading);
                if (remaining is not > 0) continue;
                var edge = component[passage.Visit];
                long visit = VisitOrdinal(passage.Visit);
                string id = FormattableString.Invariant($"toll:{passage.Graph.PrefabUid:X16}:{edge.StartNodeUid:X16}:{visit}:{route.ContinuityGeneration}");
                double station = remaining.Value + player.Along - passage.Entry;
                yield return new(visit,edge,station,
                    new(id, ManeuverKind.ApproachTollGate, remaining.Value, edge.Id, edge.Id)
                    { EntryDistanceMeters = passage.Entry - player.Along, EndDistanceMeters = remaining });
            }
        }
    }

    public void Reset()
    {
        tracked.Clear();
        speech.Clear();
        gates = null;
        continuity = null;
        plans.Clear();
    }

    private static Passage[] Build(RouteComponent component, TollGateMap map,Action<MapQueryIssue>? reportMapIssue)
    {
        var result = new List<Passage>();
        double offset = 0;
        for (int visit = 0; visit < component.Count; visit++)
        {
            var edge = component[visit];
            double end = offset + RouteGeometry.Length(edge);
            if (edge.LanePaths.FirstOrDefault()?.NativeGeometry is { } geometry)
            {
                if (map.Dependency(geometry.PrefabUid) is { } missing) reportMapIssue?.Invoke(missing);
                else if (map.HasGates && TollRoutePassage.Build(edge,map,reportMapIssue) is {} passage)
                    result.Add(new(visit, offset, end, passage));
            }
            offset = end;
        }
        return result.ToArray();
    }
}
