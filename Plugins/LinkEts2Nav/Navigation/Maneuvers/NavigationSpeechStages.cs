namespace LinkEts2Nav.Core.Guidance;

internal readonly record struct NavigationPreview(double? InitialDistance, int? FirstStage, int? SpokenMeters);

/// <summary>Builds the common preview, distance and execution points after the first briefing is placed.</summary>
internal static class NavigationSpeechStages
{
    private static readonly int[] Stages = [NavigationPrompts.MaximumPreviewDistanceMeters,500,200,100];
    internal const int JunctionLaneDistance=200;

    internal static int? Classify(double distance) => DistancePreviewStages.FirstStage(distance, Stages);

    internal static NavigationPreview Preview(NavigationActionVisit visit)
    {
        if (visit.BriefingAlong is not { } start) return default;
        double distance = Math.Max(0, visit.Along - start);
        return new(distance, Classify(distance), distance >= 50 ? (int)NavigationPrompts.RoundDistance(distance) : null);
    }

    internal static void Add(NavigationActionVisit state, NavigationPreview preview, int ordinal, int countStage,
        bool active, bool silent, List<SpeechTrigger> triggers)
    {
        var m = state.Maneuver;
        var initial = preview.InitialDistance;
        var firstStage = preview.FirstStage;
        string overviewId=state.Id+":overview";
        if(!m.ExecutionOnly&&initial is >=50)
        {
            int rounded=preview.SpokenMeters!.Value;
            var utterance = initial > Stages[0] ? NavigationPrompts.ContinueUtterance(initial.Value)
                : AtDistance(m, rounded, firstStage == countStage ? ordinal : 0, Instruction(m, firstStage ?? rounded));
            triggers.Add(new(overviewId,state.Id,SpeechTriggerKind.Overview,state.BriefingAlong!.Value,utterance.Text)
                {Content=utterance.Content,Enabled=active,DistanceStageMeters=firstStage,StrictCrossing=state.BriefingStrict,SequenceOrder=-initial.Value,Silent=silent,SkipAtSpeedKph=firstStage==100?60:null});
        }
        foreach(int stage in Stages)
        {
            if(m.ExecutionOnly||initial is null||!DistancePreviewStages.Includes(initial.Value,stage,Stages))continue;
            var utterance = AtDistance(m, stage, stage == countStage ? ordinal : 0, Instruction(m, stage));
            triggers.Add(new(state.Id+":"+stage,state.Id,SpeechTriggerKind.Advance,state.Along-stage,utterance.Text)
                {Content=utterance.Content,Enabled=active,DistanceStageMeters=stage,Silent=silent,SequenceOrder=-stage,SkipAtSpeedKph=stage==100?60:null});
        }
        if(state.BriefingAlong is {} start)
        {
            double executionAlong=ExecutionPoint(state);
            bool strict=executionAlong==start&&state.BriefingStrict;
            // A preceding action can leave no part of this action's interval
            // available. Its normal end still closes the series; do not cue it late.
            if(state.EndAlong is {} finish&&(executionAlong>finish||executionAlong==finish&&strict))return;
            var execution = Execution(m);
            triggers.Add(new(state.Id+":execute",state.Id,SpeechTriggerKind.Execution,executionAlong,execution.Text)
                {Content=execution.Content,Enabled=active,StrictCrossing=strict,Silent=silent,Priority=0,SequenceOrder=m.ExecutionOnly?m.SpeechSequenceOrder:0,
                    Window=new(start,ExecutionDue,state.BriefingStrict)});
        }
    }

    internal static SpeechUtterance Execution(NavigationManeuver maneuver)
    {
        string? instruction = maneuver.ExecutionInstruction ?? Instruction(maneuver, 0);
        string text = NavigationPrompts.Execute(maneuver.Kind, instruction);
        var cue = NavigationAudioWording.Bind(text, Content(maneuver, text), instruction);
        return maneuver.DestinationCompanyCandidate is { } name
            ? cue with { Content = cue.Content! with { PlaceName = new(name, Company: true) } }
            : cue;
    }

    private static SpeechUtterance AtDistance(NavigationManeuver maneuver, int meters, int ordinal, string? instruction)
    {
        string text = NavigationPrompts.AtDistance(maneuver.Kind, meters, ordinal, instruction);
        return NavigationAudioWording.Bind(text, Content(maneuver, text), instruction);
    }

    internal static SpeechContent? Content(NavigationManeuver maneuver,string text,bool allowRecordedFallback=false)
    {
        if(maneuver.PlaceSpeech is {} place)
            return NamedSpeechWording.Bind(text,place.Prefix,place.First,place.Suffix,place.GenericText,place.Bridge,place.Second,
                allowRecordedFallback);
        if(maneuver.DestinationCompanyName is not {} company)return null;
        return NamedSpeechWording.Bind(text,"到达",company,"货场附近，本次导航结束","到达目的地附近，导航结束",
                allowRecordedFallback:allowRecordedFallback)
            ??NamedSpeechWording.Bind(text,"到达",company,"货场","到达目的地",allowRecordedFallback:allowRecordedFallback);
    }

    internal static string? Instruction(NavigationManeuver m,int stage)=>stage<=JunctionLaneDistance&&m.JunctionLaneInstruction is {} lanes
        ?lanes:stage is 0 or 100?m.NearInstruction??m.Instruction:m.Instruction;
    internal static double ExecutionPoint(NavigationActionVisit state)
        =>Math.Max(state.Along-20,state.BriefingAlong??state.Along);

    private static bool ExecutionDue(SpeechTriggerContext context)
        =>context.DistanceToEventMeters<=Math.Max(0,context.SpeedMetersPerSecond)*2;

}
