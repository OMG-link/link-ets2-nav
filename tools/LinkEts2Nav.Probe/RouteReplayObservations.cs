using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using static LinkEts2Nav.Probe.RouteReplayComparison;
using static LinkEts2Nav.Probe.RouteReplayComparison.Field;

namespace LinkEts2Nav.Probe;

internal static class RouteReplayObservations
{
    internal static Frame Read(NavigationDiagnostic navigation, RandomRouteAudit.FrameEvidence evidence,
        GuidanceSourcePlan? published, RouteReplayFrame frame)
    {
        var route = evidence.Route;
        var location = new List<Field>
        {
            Exact("availability", route.Availability), Exact("sdkNodeIndex", route.CurrentNodeIndex),
            Exact("sdkNodeOrdinal", route.FirstNodeOrdinal + route.CurrentNodeIndex),
            Exact("sdkNodeUid", route.CurrentNode?.Uid), Exact("matched", evidence.Projection is not null)
        };
        if (evidence.Projection is { } projection)
        {
            var edge = projection.Structure.Route[projection.Visit];
            location.AddRange([Exact("componentUid", NativeLaneGraph.ComponentUid(edge)), Exact("from", edge.StartNodeUid),
                Exact("to", edge.EndNodeUid), Exact("visit", projection.Visit),
                Point("point", projection.Point.X, projection.Point.Y, projection.Point.Z), Meters("passageAlong", projection.SegmentAlong)]);
            if (projection.Structure.Route is RouteComponent component)
            {
                var range = component.SourceNodeRanges[projection.Visit];
                location.Add(Exact("routeStartOrdinal", route.FirstNodeOrdinal + range.Start));
                location.Add(Exact("routeEndOrdinal", route.FirstNodeOrdinal + range.End));
            }
        }

        return new(new Dictionary<string, IReadOnlyList<Row>>(StringComparer.Ordinal)
        {
            ["location"] = [new(location.ToArray())],
            ["next"] = navigation.Next is { } next ? [Action(next)] : [],
            ["upcoming"] = navigation.Upcoming.Select(Action).ToArray(),
            ["published.actions"] = published?.ActionPlanning.Select(Plan).ToArray() ?? [],
            ["published.series"] = published?.Sequences.Select(Series).ToArray() ?? [],
            ["published.events"] = published?.Events.Select(item => new Row(
                Exact("id", item.Id), Exact("series", item.SequenceId), Meters("along", item.AlongMeters),
                Exact("description", item.Description), Exact("distanceKind", item.DistanceKind))).ToArray() ?? [],
            ["published.triggers"] = published?.Triggers.Select(Trigger).ToArray() ?? [],
            ["speech.queued"] = evidence.Queued.Select(item => new Row(
                Exact("source", item.Source), Exact("stage", item.Stage), Exact("eventId", item.EventId),
                Exact("triggerId", item.TriggerId), Exact("text", item.Text), Exact("content", item.Content),
                Exact("series", item.SequenceId), Exact("order", item.SequenceOrder), Exact("priority", item.Priority),
                Meters("x", frame.X), Meters("y", frame.Y), Meters("z", frame.Z))).ToArray(),
            ["speech.played"] = evidence.Played.Select(item => new Row(
                Exact("source", item.Source), Exact("stage", item.Stage), Exact("eventId", item.EventId),
                Exact("triggerId", item.TriggerId), Exact("text", item.RequestedText), Exact("content", item.Original.Content),
                Exact("spokenText", item.SpokenText), Exact("completed", item.Completed), Exact("origin", item.Origin),
                Exact("audioSource", item.AudioSource), Exact("unavailableReason", item.UnavailableReason))).ToArray()
        });
    }

    private static Row Action(NavigationManeuver action) => new(
        Exact("id", action.Id), Exact("kind", action.Kind), Exact("entryId", action.EntryId), Exact("exitId", action.ExitId),
        Exact("junctionId", action.JunctionId), Exact("routeOrdinal", action.PlanningVisitOrdinal),
        Meters("entry", action.EntryDistanceMeters), Meters("start", action.DistanceMeters), Meters("end", action.EndDistanceMeters),
        Meters("seriesStart", action.SpeechSequenceStartDistanceMeters), Exact("instruction", action.Instruction),
        Exact("laneInstruction", action.JunctionLaneInstruction), Exact("nearInstruction", action.NearInstruction),
        Exact("executionInstruction", action.ExecutionInstruction), Exact("announcement", action.AnnouncementMode),
        Exact("executionOnly", action.ExecutionOnly), Exact("placeSpeech", action.PlaceSpeech),
        Meters("approachStart", action.ApproachInterval?.StartMeters), Meters("approachEnd", action.ApproachInterval?.EndMeters));

    private static Row Plan(NavigationActionPlanning action) => new(
        Exact("eventId", action.EventId), Exact("series", action.SequenceId), Exact("kind", action.Kind),
        Exact("routeOrdinal", action.PhysicalOccurrence?.Ordinal), Exact("entryId", action.EntryEdgeId),
        Exact("exitId", action.ExitEdgeId), Exact("junctionOrdinal", action.JunctionOrdinal),
        Meters("countAt", action.OrdinalCountAlong), Meters("entry", action.EntryAlong), Meters("start", action.ActionAlong),
        Meters("end", action.ExitAlong), Meters("confirmedAt", action.ConfirmedAt), Meters("firstAt", action.FirstAlong),
        Exact("previousEvent", action.PreviousEventId), Exact("requiresCrossing", action.RequiresCrossing),
        Exact("reason", action.Reason), Exact("firstStage", action.FirstStageMeters),
        Exact("spokenPreview", action.SpokenPreviewMeters), Meters("approachStart", action.Approach?.StartMeters),
        Meters("approachEnd", action.Approach?.EndMeters));

    private static Row Series(SpeechSequence sequence) => new(
        Exact("id", sequence.Id), Exact("ended", sequence.Ended), Exact("boundaryKind", sequence.End.GetType().Name),
        Meters("end", sequence.EndAlongMeters), Exact("endOrdinal", (sequence.End as SdkPassageSpeechEnd)?.Ordinal),
        Exact("endNode", (sequence.End as SdkPassageSpeechEnd)?.NodeUid));

    private static Row Trigger(SpeechTrigger trigger) => new(
        Exact("id", trigger.Id), Exact("eventId", trigger.EventId), Exact("kind", trigger.Kind),
        Meters("along", trigger.AlongMeters), Meters("windowStart", trigger.Window?.StartAlongMeters),
        Exact("windowStrictStart", trigger.Window?.StrictStart), Exact("strictCrossing", trigger.StrictCrossing),
        Exact("text", trigger.Text), Exact("content", trigger.Content), Exact("priority", trigger.Priority),
        Exact("stage", trigger.DistanceStageMeters), Exact("order", trigger.SequenceOrder), Exact("enabled", trigger.Enabled),
        Exact("silent", trigger.Silent), Exact("skipAtSpeedKph", trigger.SkipAtSpeedKph), Exact("supersedes", trigger.Supersedes));
}
