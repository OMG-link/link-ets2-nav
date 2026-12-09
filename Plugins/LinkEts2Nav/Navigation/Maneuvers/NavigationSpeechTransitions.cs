namespace LinkEts2Nav.Core.Guidance;

/// <summary>Composes adjacent action wording and preserves independent ownership of straight-ahead cues.</summary>
internal sealed class NavigationSpeechTransitions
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
    private sealed record ExecutionInput(NavigationManeuver Action,double Along,double? End,double? Briefing,
        NavigationManeuver? Next,double? NextAlong,double? NextBriefing,double? AssistAlong,string? AssistText);
    private readonly Dictionary<string,(ExecutionInput Input,SpeechUtterance Wording)> wordingByAction=new(StringComparer.Ordinal);

    internal void Reset()=>wordingByAction.Clear();

    public SpeechSequence[] Apply(IReadOnlyList<NavigationActionVisit> ordered,
        IReadOnlyList<SpeechSequence> sequences,IReadOnlyList<SpeechSequence> auxiliaries,ICollection<string> rebuilt)
    {
        var positions=ordered.Select((visit,index)=>(visit.Id,index)).ToDictionary(item=>item.Id,item=>item.index,StringComparer.Ordinal);
        var passages=auxiliaries.Where(sequence=>!sequence.Ended).SelectMany(sequence=>sequence.Triggers
            .Where(trigger=>trigger.Kind==SpeechTriggerKind.ActionAssist&&trigger.Window is not null&&!trigger.Silent)
            .Select(trigger=>(Trigger:trigger,Event:sequence.Events.First(e=>e.Id==trigger.EventId))))
            .OrderBy(passage=>passage.Event.AlongMeters).ToArray();
        return sequences.Select(sequence=>sequence.MapTriggers(trigger=>
        {
            if(trigger.Kind!=SpeechTriggerKind.Execution)return trigger;
            int index=positions[trigger.EventId], nextIndex=ActionIndex(ordered,index+1);
            var state=ordered[index];
            var next=nextIndex>=0?ordered[nextIndex]:null;
            var canCombine=CanCombineAfter(state.Maneuver);
            if(next is not null&&state.EndAlong is {} end&&next.Along-end is not (>=0 and <CombinationRange))next=null;
            var nextAction=canCombine?ordered.FirstOrDefault(visit=>visit.Along>state.Along
                &&NavigationEventPlanner.IsNavigationAction(visit.Maneuver)):null;
            var assist=canCombine?passages.FirstOrDefault(passage=>passage.Event.AlongMeters>state.Along
                &&passage.Event.AlongMeters<(nextAction?.Along??double.PositiveInfinity)
                &&passage.Event.AlongMeters-state.Along<CombinationRange):default;
            var input=new ExecutionInput(state.Wording,state.Along,state.EndAlong,state.BriefingAlong,
                canCombine?next?.Wording:null,canCombine?next?.Along:null,canCombine?next?.BriefingAlong:null,
                assist.Event?.AlongMeters,assist.Trigger?.Text);
            if(!wordingByAction.TryGetValue(state.Id,out var cached)||cached.Input!=input)
            {
                var wording=assist.Event is null?Execution(state,next):JoinPassage(state,assist.Event,assist.Trigger);
                wordingByAction[state.Id]=cached=(input,wording);
                rebuilt.Add(state.Id);
            }
            return trigger with{Text=cached.Wording.Text,Content=cached.Wording.Content};
        })).ToArray();
    }

    // The straight assist keeps its independent series and is only covered by completed playback.
    private static SpeechUtterance JoinPassage(NavigationActionVisit state,GuidanceEvent following,SpeechTrigger trigger)
    {
        var action=state.Maneuver;
        string? instruction=action.ExecutionInstruction??NavigationSpeechStages.Instruction(action,0);
        string alone=NavigationPrompts.Execute(action.Kind,instruction);
        string text=NavigationPrompts.Then(alone,ManeuverKind.Straight,following.AlongMeters-state.Along,trigger.Text.TrimEnd('\u3002'));
        return NavigationAudioWording.Bind(text,NavigationSpeechStages.Content(action,text),instruction,trigger.Text);
    }

    private static int ActionIndex(IReadOnlyList<NavigationActionVisit> list,int start)
    {for(int i=start;i<list.Count;i++)if(NavigationEventPlanner.IsNavigationAction(list[i].Maneuver))return i;return -1;}
    private static SpeechUtterance Execution(NavigationActionVisit current,NavigationActionVisit? following)
    {
        var m=current.Maneuver;
        string? instruction = m.ExecutionInstruction ?? NavigationSpeechStages.Instruction(m, 0);
        string text = NavigationPrompts.Execute(m.Kind, instruction);
        var main = NavigationAudioWording.Bind(text, NavigationSpeechStages.Content(m, text, allowRecordedFallback: true), instruction);
        if(!CanCombineAfter(m))return main;
        if(following is null||following.Maneuver.AnnouncementMode!=NavigationAnnouncementMode.Normal
            ||following.Maneuver.ExecutionOnly||following.Maneuver.JunctionId==m.JunctionId)return main;
        if (current.EndAlong is not {} end || end < current.Along || following.BriefingAlong is not {} briefing) return main;
        double afterExit = following.Along - end;
        double available = following.Along - briefing;
        // Eligibility starts at the physical exit. The spoken distance starts at the current action.
        double spokenDistance = following.Along - current.Along;
        if (afterExit is not (>= 0 and < CombinationRange) || available is not (>= 0 and < CombinationRange)
            || spokenDistance is not (> 0 and < 10_000)) return main;
        string? nextInstruction=following.Maneuver.Kind==ManeuverKind.Destination&&following.Maneuver.DestinationCompanyName is {} company
            ?"到达"+company+"货场":following.Maneuver.Instruction;
        if(following.Maneuver.JunctionLaneInstruction is {} lanes)
        {
            double executionPoint=NavigationSpeechStages.ExecutionPoint(current);
            if(following.Along-executionPoint<=NavigationSpeechStages.JunctionLaneDistance)nextInstruction=lanes;
            else if(following.Maneuver.Kind==ManeuverKind.ChooseLanes)return main;
        }
        string combined=NavigationPrompts.Then(text,following.Maneuver.Kind,spokenDistance,nextInstruction);
        var head=NavigationSpeechStages.Content(m,combined);
        var tail=NavigationSpeechStages.Content(following.Maneuver,combined);
        var content=head??tail;
        if(head?.Names is {} first&&tail?.Names is {} second)
        {
            int start=first.Prefix.Length+first.First.Length+(first.Bridge?.Length??0)+(first.Second?.Length??0);
            if(second.Prefix.Length>=start)
            {
                string generic=NavigationSpeechStages.Content(following.Maneuver,first.GenericText)?.Names?.GenericText??first.GenericText;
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
