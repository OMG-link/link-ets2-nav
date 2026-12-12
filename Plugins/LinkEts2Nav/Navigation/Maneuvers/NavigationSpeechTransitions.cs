namespace LinkEts2Nav.Core.Guidance;

/// <summary>Composes wording for adjacent navigation actions.</summary>
internal sealed class NavigationSpeechTransitions
{
    private const double CombinationRange=100;

    internal static bool CanCombineAfter(NavigationManeuver action) =>
        !action.ExecutionOnly && action.Kind is not (ManeuverKind.EnterRoundabout or ManeuverKind.ApproachTollGate or ManeuverKind.ApproachBorderStation or ManeuverKind.Destination or ManeuverKind.BoardFerry)
        && action.AnnouncementMode==NavigationAnnouncementMode.Normal;

    internal static bool KnowsFollowingWording(NavigationActionVisit current,NavigationActionVisit? next,
        double knownThrough,bool routeEndKnown)
    {
        if(!CanCombineAfter(current.Maneuver))return true;
        if(next is not null)return next.BoundaryOnly || next.BriefingAlong is not null
            || next.Maneuver.ExecutionOnly || next.Maneuver.AnnouncementMode!=NavigationAnnouncementMode.Normal
            || next.Maneuver.JunctionId==current.Maneuver.JunctionId
            || current.EndAlong is {} end && next.Along-end is not (>=0 and <CombinationRange);
        return routeEndKnown || current.EndAlong is {} boundary && knownThrough-boundary>=CombinationRange;
    }
    private sealed record ExecutionInput(NavigationManeuver Action,double Along,double? End,double? Briefing,
        NavigationManeuver? Next,double? NextAlong,double? NextBriefing);
    private readonly Dictionary<string,(ExecutionInput Input,SpeechUtterance Wording)> wordingByAction=new(StringComparer.Ordinal);

    internal void Reset()=>wordingByAction.Clear();

    public SpeechSequence[] Apply(IReadOnlyList<NavigationActionVisit> ordered,
        IReadOnlyList<SpeechSequence> sequences,ICollection<string> rebuilt)
    {
        var positions=ordered.Select((visit,index)=>(visit.Id,index)).ToDictionary(item=>item.Id,item=>item.index,StringComparer.Ordinal);
        return sequences.Select(sequence=>sequence.MapTriggers(trigger=>
        {
            if(trigger.Kind!=SpeechTriggerKind.Execution||sequence.End is SdkPassageSpeechEnd)return trigger;
            int index=positions[trigger.EventId], nextIndex=ActionIndex(ordered,index+1);
            var state=ordered[index];
            var next=nextIndex>=0?ordered[nextIndex]:null;
            var canCombine=CanCombineAfter(state.Maneuver);
            if(next is not null&&state.EndAlong is {} end&&next.Along-end is not (>=0 and <CombinationRange))next=null;
            var input=new ExecutionInput(state.Wording,state.Along,state.EndAlong,state.BriefingAlong,
                canCombine?next?.Wording:null,canCombine?next?.Along:null,canCombine?next?.BriefingAlong:null);
            if(!wordingByAction.TryGetValue(state.Id,out var cached)||cached.Input!=input)
            {
                var wording=Execution(state,next);
                wordingByAction[state.Id]=cached=(input,wording);
                rebuilt.Add(state.Id);
            }
            return trigger with{Text=cached.Wording.Text,Content=cached.Wording.Content};
        })).ToArray();
    }

    private static int ActionIndex(IReadOnlyList<NavigationActionVisit> list,int start)
    {for(int i=start;i<list.Count;i++)if(NavigationEventPlanner.IsNavigationAction(list[i].Maneuver))return i;return -1;}
    private static SpeechUtterance Execution(NavigationActionVisit current,NavigationActionVisit? following)
    {
        var m=current.Maneuver;
        var main = NavigationSpeechStages.Execution(m);
        if(!CanCombineAfter(m))return main;
        if(following is null||following.Maneuver.AnnouncementMode!=NavigationAnnouncementMode.Normal
            ||following.Maneuver.SdkPassageEnd is not null||following.Maneuver.ExecutionOnly||following.Maneuver.JunctionId==m.JunctionId)return main;
        if (current.EndAlong is not {} end || end < current.Along || following.BriefingAlong is not {} briefing) return main;
        double afterExit = following.Along - end;
        double available = following.Along - briefing;
        // Eligibility starts at the physical exit. The spoken distance starts at the current action.
        double spokenDistance = following.Along - current.Along;
        if (afterExit is not (>= 0 and < CombinationRange) || available is not (>= 0 and < CombinationRange)
            || spokenDistance is not (> 0 and < 10_000)) return main;
        var next = following.Maneuver;
        if (following.Along - NavigationSpeechStages.ExecutionPoint(current) > NavigationSpeechStages.JunctionLaneDistance)
        {
            if (next.Kind == ManeuverKind.ChooseLanes) return main;
            if (next.JunctionLaneInstruction is { } lanes)
                next = next with
                {
                    JunctionLaneInstruction = null, NearInstruction = null,
                    ExecutionInstruction = next.ExecutionInstruction == lanes ? null : next.ExecutionInstruction
                };
        }
        var tail = NavigationSpeechStages.Execution(next);
        return NavigationPrompts.Then(main, following.Maneuver.Kind, spokenDistance, tail);
    }
}
