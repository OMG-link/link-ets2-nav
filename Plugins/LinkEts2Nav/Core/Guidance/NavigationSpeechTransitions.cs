namespace LinkEts2Nav.Core.Guidance;

/// <summary>Composes adjacent action wording and preserves independent ownership of straight-ahead cues.</summary>
internal static class NavigationSpeechTransitions
{
    public static SpeechSequence[] Apply(IReadOnlyList<NavigationActionVisit> ordered,
        IReadOnlyList<SpeechSequence> sequences, IReadOnlyList<SpeechSequence> auxiliaries, double playerAlong)
    {
        var instructions = ordered.Select((visit, index) => (visit.Id, Text: Execution(ordered, index, playerAlong)))
            .ToDictionary(visit => visit.Id, visit => visit.Text);
        var spoken = sequences.Select(sequence => sequence.MapTriggers(trigger => trigger.Kind == SpeechTriggerKind.Execution
            ? trigger with { Text = instructions[trigger.EventId] } : trigger)).ToArray();
        return JoinPassages(ordered, spoken, auxiliaries);
    }

    // Keep physical series independent. Playback confirms the optional second
    // clause before retiring its own trigger; queueing the first clause is not enough.
    private static SpeechSequence[] JoinPassages(IReadOnlyList<NavigationActionVisit> ordered,
        IReadOnlyList<SpeechSequence> sequences,IReadOnlyList<SpeechSequence> auxiliaries)
    {
        var passages=auxiliaries.Where(s=>!s.Ended).SelectMany(s=>s.Triggers
            .Where(t=>t.Kind==SpeechTriggerKind.ActionAssist&&t.Window is not null&&!t.Silent)
            .Select(t=>(Sequence:s,Trigger:t,Event:s.Events.First(e=>e.Id==t.EventId))))
            .OrderBy(p=>p.Event.AlongMeters).ToArray();
        return sequences.Select(s=>s.MapTriggers(t=>
        {
            if(t.Kind!=SpeechTriggerKind.Execution)return t;
            var state=ordered.FirstOrDefault(p=>p.Id==t.EventId);
            if(state is null||state.Maneuver.ExecutionOnly||state.Maneuver.Kind is ManeuverKind.EnterRoundabout or ManeuverKind.ApproachTollGate
                ||state.Maneuver.AnnouncementMode!=NavigationAnnouncementMode.Normal)return t;
            double nextAction=ordered.Where(p=>p.Along>state.Along&&NavigationEventPlanner.IsNavigationAction(p.Maneuver))
                .Select(p=>p.Along).DefaultIfEmpty(double.PositiveInfinity).Min();
            var following=passages.FirstOrDefault(p=>p.Event.AlongMeters>state.Along
                &&p.Event.AlongMeters<nextAction&&p.Event.AlongMeters-state.Along<100);
            if(following.Event is null)return t;
            string alone=NavigationPrompts.Execute(state.Maneuver.Kind,state.Maneuver.ExecutionInstruction??NavigationSpeechStages.Instruction(state.Maneuver,0));
            return t with{Text=NavigationPrompts.Then(alone,ManeuverKind.Straight,
                following.Event.AlongMeters-state.Along,following.Trigger.Text.TrimEnd('\u3002')),
                FollowOn=new(following.Event.Id,following.Sequence.Id,following.Trigger.Id,alone)};
        })).ToArray();
    }

    private static int ActionIndex(IReadOnlyList<NavigationActionVisit> list,int start)
    {for(int i=start;i<list.Count;i++)if(NavigationEventPlanner.IsNavigationAction(list[i].Maneuver))return i;return -1;}
    private static string Execution(IReadOnlyList<NavigationActionVisit> list,int i,double playerAlong)
    {
        var m=list[i].Maneuver;string text=NavigationPrompts.Execute(m.Kind,m.ExecutionInstruction??NavigationSpeechStages.Instruction(m,0));
        if(m.ExecutionOnly||m.Kind is ManeuverKind.EnterRoundabout or ManeuverKind.ApproachTollGate||m.AnnouncementMode!=NavigationAnnouncementMode.Normal)return text;
        int next=ActionIndex(list,i+1);if(next<0||list[next].Maneuver.ExecutionOnly||list[next].Maneuver.JunctionId==m.JunctionId)return text;
        var current = list[i];
        var following = list[next];
        if (current.EndAlong is not {} end || end < current.Along || following.BriefingAlong is not {} briefing) return text;
        double afterExit = following.Along - end;
        double available = following.Along - briefing;
        // Eligibility starts at the physical exit. The spoken distance starts at the current action.
        double spokenDistance = following.Along - current.Along;
        if (afterExit is not (>= 0 and < 100) || available is not (>= 0 and < 100)
            || spokenDistance is not (> 0 and < 10_000)) return text;
        string? nextInstruction=list[next].Maneuver.Kind==ManeuverKind.Destination&&list[next].Maneuver.DestinationCompanyName is {} company
            ?"到达"+company+"货场":list[next].Maneuver.Instruction;
        if(list[next].Maneuver.JunctionLaneInstruction is {} lanes)
        {
            if(list[next].Along-playerAlong<=NavigationSpeechStages.JunctionLaneDistance)nextInstruction=lanes;
            else if(list[next].Maneuver.Kind==ManeuverKind.ChooseLanes)return text;
        }
        return NavigationPrompts.Then(text,list[next].Maneuver.Kind,spokenDistance,nextInstruction);
    }
}
