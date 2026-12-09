namespace LinkEts2Nav.Core.Guidance;

/// <summary>Composes adjacent action wording and preserves independent ownership of straight-ahead cues.</summary>
internal static class NavigationSpeechTransitions
{
    private const double CombinationRange=100;

    internal static bool CanCombineAfter(NavigationManeuver action) =>
        !action.ExecutionOnly && action.Kind is not (ManeuverKind.EnterRoundabout or ManeuverKind.ApproachTollGate or ManeuverKind.Destination)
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
    public static SpeechSequence[] Apply(IReadOnlyList<NavigationActionVisit> ordered,
        IReadOnlyList<SpeechSequence> sequences, IReadOnlyList<SpeechSequence> auxiliaries)
    {
        var instructions = ordered.Select((visit, index) => (visit.Id, Wording: Execution(ordered, index)))
            .ToDictionary(visit => visit.Id, visit => visit.Wording);
        var spoken = sequences.Select(sequence => sequence.MapTriggers(trigger => trigger.Kind == SpeechTriggerKind.Execution
            ? trigger with { Text = instructions[trigger.EventId].Text,Content=instructions[trigger.EventId].Content }
            : trigger)).ToArray();
        return JoinPassages(ordered, spoken, auxiliaries);
    }

    // Compose the wording while leaving the auxiliary series independent.
    private static SpeechSequence[] JoinPassages(IReadOnlyList<NavigationActionVisit> ordered,
        IReadOnlyList<SpeechSequence> sequences,IReadOnlyList<SpeechSequence> auxiliaries)
    {
        var passages=auxiliaries.Where(s=>!s.Ended).SelectMany(s=>s.Triggers
            .Where(t=>t.Kind==SpeechTriggerKind.ActionAssist&&t.Window is not null&&!t.Silent)
            .Select(t=>(Trigger:t,Event:s.Events.First(e=>e.Id==t.EventId))))
            .OrderBy(p=>p.Event.AlongMeters).ToArray();
        return sequences.Select(s=>s.MapTriggers(t=>
        {
            if(t.Kind!=SpeechTriggerKind.Execution)return t;
            var state=ordered.FirstOrDefault(p=>p.Id==t.EventId);
            if(state is null||!CanCombineAfter(state.Maneuver))return t;
            double nextAction=ordered.Where(p=>p.Along>state.Along&&NavigationEventPlanner.IsNavigationAction(p.Maneuver))
                .Select(p=>p.Along).DefaultIfEmpty(double.PositiveInfinity).Min();
            var following=passages.FirstOrDefault(p=>p.Event.AlongMeters>state.Along
                &&p.Event.AlongMeters<nextAction&&p.Event.AlongMeters-state.Along<CombinationRange);
            if(following.Event is null)return t;
            string? instruction = state.Maneuver.ExecutionInstruction ?? NavigationSpeechStages.Instruction(state.Maneuver, 0);
            string alone = NavigationPrompts.Execute(state.Maneuver.Kind, instruction);
            string text=NavigationPrompts.Then(alone,ManeuverKind.Straight,
                following.Event.AlongMeters-state.Along,following.Trigger.Text.TrimEnd('\u3002'));
            return t with{Text=text,Content=NavigationAudioWording.Bind(text, NavigationSpeechStages.Content(state.Maneuver, text), instruction, following.Trigger.Text).Content};
        })).ToArray();
    }

    private static int ActionIndex(IReadOnlyList<NavigationActionVisit> list,int start)
    {for(int i=start;i<list.Count;i++)if(NavigationEventPlanner.IsNavigationAction(list[i].Maneuver))return i;return -1;}
    private static SpeechUtterance Execution(IReadOnlyList<NavigationActionVisit> list,int i)
    {
        var m = list[i].Maneuver;
        string? instruction = m.ExecutionInstruction ?? NavigationSpeechStages.Instruction(m, 0);
        string text = NavigationPrompts.Execute(m.Kind, instruction);
        var main = NavigationAudioWording.Bind(text, NavigationSpeechStages.Content(m, text, allowRecordedFallback: true), instruction);
        if(!CanCombineAfter(m))return main;
        int next=ActionIndex(list,i+1);if(next<0||list[next].Maneuver.AnnouncementMode!=NavigationAnnouncementMode.Normal||list[next].Maneuver.ExecutionOnly||list[next].Maneuver.JunctionId==m.JunctionId)return main;
        var current = list[i];
        var following = list[next];
        if (current.EndAlong is not {} end || end < current.Along || following.BriefingAlong is not {} briefing) return main;
        double afterExit = following.Along - end;
        double available = following.Along - briefing;
        // Eligibility starts at the physical exit. The spoken distance starts at the current action.
        double spokenDistance = following.Along - current.Along;
        if (afterExit is not (>= 0 and < CombinationRange) || available is not (>= 0 and < CombinationRange)
            || spokenDistance is not (> 0 and < 10_000)) return main;
        string? nextInstruction=list[next].Maneuver.Kind==ManeuverKind.Destination&&list[next].Maneuver.DestinationCompanyName is {} company
            ?"到达"+company+"货场":list[next].Maneuver.Instruction;
        if(list[next].Maneuver.JunctionLaneInstruction is {} lanes)
        {
            double executionPoint=NavigationSpeechStages.ExecutionPoint(current);
            if(following.Along-executionPoint<=NavigationSpeechStages.JunctionLaneDistance)nextInstruction=lanes;
            else if(list[next].Maneuver.Kind==ManeuverKind.ChooseLanes)return main;
        }
        string combined=NavigationPrompts.Then(text,list[next].Maneuver.Kind,spokenDistance,nextInstruction);
        var head=NavigationSpeechStages.Content(m,combined);
        var tail=NavigationSpeechStages.Content(list[next].Maneuver,combined);
        var content=head??tail;
        if(head?.Names is {} first&&tail?.Names is {} second)
        {
            int start=first.Prefix.Length+first.First.Length+(first.Bridge?.Length??0)+(first.Second?.Length??0);
            if(second.Prefix.Length>=start)
            {
                string generic=NavigationSpeechStages.Content(list[next].Maneuver,first.GenericText)?.Names?.GenericText??first.GenericText;
                content=new(Names:first with
                {
                    Suffix="",GenericText=generic,
                    Following=second with{Prefix=second.Prefix[start..]}
                });
            }
        }
        return NavigationAudioWording.Bind(combined, content, instruction, nextInstruction);
    }
}
