namespace LinkEts2Nav.Core.Guidance;

public enum NavigationBriefingReason
{
    WaitingForPreviousExit,
    ConfirmedPosition,
    CurrentPassageExit,
    PreviousExit,
    LaneAndDirection,
    PassageOnly,
    EnvironmentPreview,
    WaitingForActionEvidence,
    WaitingForCombination,
    WaitingForPreviousPlan
}

/// <summary>Evidence and timing for one action in its source's route coordinate frame.</summary>
public sealed record NavigationActionPlanning(string EventId, string SequenceId, ManeuverKind Kind,
    double ConfirmedAt, double? EntryAlong, double ActionAlong, double? ExitAlong, LaneActionInterval? Approach,
    string? PreviousEventId, double? FirstAlong, bool RequiresCrossing, NavigationBriefingReason Reason,
    int? FirstStageMeters, int? SpokenPreviewMeters)
{
    public string? JunctionId { get; init; }
    public string? EntryEdgeId { get; init; }
    public string? ExitEdgeId { get; init; }
    public double? OrdinalCountAlong { get; init; }
    public int? JunctionOrdinal { get; init; }

    internal NavigationActionPlanning Translate(double offset) => this with
    {
        ConfirmedAt = ConfirmedAt + offset, EntryAlong = EntryAlong + offset, ActionAlong = ActionAlong + offset,
        ExitAlong = ExitAlong + offset, FirstAlong = FirstAlong + offset, OrdinalCountAlong = OrdinalCountAlong + offset,
        Approach = Approach is { } interval ? new(interval.StartMeters + offset, interval.EndMeters + offset) : null
    };
}

/// <summary>Determines when the driver can first be briefed, using the real end of the previous passage.</summary>
internal static class NavigationBriefing
{
    public static void Place(NavigationActionVisit state, NavigationActionVisit? predecessor, double playerAlong,
        double? initialBoundaryAlong)
    {
        var m = state.Maneuver;
        if (predecessor is null && state.PredecessorId is not null && state.BriefingAlong > playerAlong)
        {
            state.BriefingAlong = null;
            state.BriefingStrict = false;
        }
        state.PredecessorId = predecessor?.Id;
        if (predecessor is { EndAlong: null })
        {
            state.BriefingAlong = null;
            state.BriefingStrict = false;
            state.BriefingReason = NavigationBriefingReason.WaitingForPreviousExit;
            return;
        }
        if(state.BriefingAlong is not null&&predecessor?.EndAlong is {} refinedEnd)
        {
            state.BriefingReason = NavigationBriefingReason.PreviousExit;
            state.BriefingAlong=Math.Max(state.DiscoveredAlong,refinedEnd);
            state.BriefingStrict=state.BriefingAlong==refinedEnd;
        }
        if(state.BriefingAlong is null)
        {
            // An unknown previous end is not the previous action's start.
            if(predecessor is null)
            {
                // Starting the plugin inside an existing component must not
                // defer that component's own child cues to its external exit.
                bool insideOwnSeries=m.ExecutionOnly&&(state.SequenceStartAlong<playerAlong
                    ||state.SequenceStartAlong==playerAlong&&state.EndAlong==initialBoundaryAlong);
                double? boundary=insideOwnSeries?null:initialBoundaryAlong;
                state.BriefingReason = boundary >= playerAlong
                    ? NavigationBriefingReason.CurrentPassageExit : NavigationBriefingReason.ConfirmedPosition;
                state.BriefingAlong=Math.Max(playerAlong,boundary??playerAlong);
                state.BriefingStrict=boundary is {} end&&state.BriefingAlong==end;
            }
            else if(predecessor.EndAlong is {} end)
            {
                state.BriefingReason = NavigationBriefingReason.PreviousExit;
                state.BriefingAlong=Math.Max(playerAlong,end);state.BriefingStrict=state.BriefingAlong==end;
            }
        }
        if(m.JunctionLaneInstruction is not null&&state.BriefingAlong is {} briefing
            &&state.Along-briefing>NavigationSpeechStages.JunctionLaneDistance&&(m.Kind==ManeuverKind.ChooseLanes
                ||NavigationSpeechStages.Classify(state.Along-briefing)==NavigationSpeechStages.JunctionLaneDistance))
        {
            // If the first briefing already belongs to the 200 m stage, give
            // direction and lanes together at that point.
            state.BriefingAlong=state.Along-NavigationSpeechStages.JunctionLaneDistance;state.BriefingStrict=false;state.BriefingReason = NavigationBriefingReason.LaneAndDirection;
        }
    }
}
