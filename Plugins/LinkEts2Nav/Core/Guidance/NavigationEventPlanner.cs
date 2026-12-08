namespace LinkEts2Nav.Core.Guidance;

/// <summary>Places speech on the route when actions are discovered, never when they become current.</summary>
public sealed class NavigationEventPlanner(string source = "navigation")
{
    private readonly NavigationActionVisits visits = new();
    private readonly EnvironmentPreviewPlanner environment=new();
    private string? session, frame;
    private double? origin;
    internal void ResumeAfterFerry(string nextSession) => session = nextSession;
    public void Reset(){visits.Reset(null);environment.Reset();session=frame=null;origin=null;}

    public GuidanceSourcePlan Build(string sessionId,string routeRevision,DateTimeOffset observedAt,
        double playerAlong,IReadOnlyList<NavigationManeuver> maneuvers,bool active,bool deferred,
        bool confirmedContinuation,SpeechTriggerScheduler scheduler,string? coordinateFrame=null,
        double? initialBoundaryAlong=null,bool replaceRoute=false,double? confirmedContinuationEndAlong=null,long? sdkRouteGeneration=null,
        IReadOnlyList<NavigationManeuver>? passageConstraints=null)
    {
        if(session!=sessionId||frame!=coordinateFrame){Reset();session=sessionId;frame=coordinateFrame;visits.Reset(frame);}
        origin ??= playerAlong;
        var replacedSequences = new HashSet<string>(StringComparer.Ordinal);
        var ordered = visits.Align(playerAlong, maneuvers, replaceRoute, sdkRouteGeneration, source, scheduler, replacedSequences, passageConstraints ?? []);
        var sites=ordered.Select(p=>new JunctionSpeechSite(p.Id,p.Maneuver.JunctionId??p.Id,p.Along,p.EndAlong,p.DiscoveredAlong,
            p.Maneuver.Kind==ManeuverKind.Straight,p.Maneuver.IsMinorStraight&&p.Maneuver.JunctionKind==NavigationJunctionKind.Ordinary,
            IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly,p.Maneuver.StraightExitSides)).ToArray();
        var counted=new HashSet<string>(StringComparer.Ordinal);
        // Retained action plans also retain the meaning of their earlier fixed
        // count point after its series ends. No extra "already counted" cache.
        foreach(var p in ordered.Where(p=>!p.BoundaryOnly&&UsesPassageHelpers(p.Maneuver)&&p.BriefingAlong is not null))
            foreach(var site in JunctionSpeechPlanner.CountedStraights(sites,
                Math.Max(p.BriefingAlong!.Value,p.Along-500),
                p.Along,p.Maneuver.JunctionId??p.Id))counted.Add(site.Id);
        var auxiliaries=new List<SpeechSequence>();
        var events=new List<GuidanceEvent>();var triggers=new List<SpeechTrigger>();
        var environmentEvents=new List<EnvironmentPreviewEvent>();
        var sequences=new Dictionary<string,(double? End,bool Ended)>(StringComparer.Ordinal);
        for(int i=0;i<ordered.Length;i++)
        {
            var state=ordered[i];var m=state.Maneuver;
            if (state.BoundaryOnly) continue;
            string sequence=visits.SequenceId(state);
            if(scheduler.IsConsumed(source,SpeechSequence.EndTriggerId(sequence)))continue;
            if(m.AnnouncementMode==NavigationAnnouncementMode.DistancePreview)
            {
                SpeechUtterance Wording(int meters) => NavigationAudioWording.Bind(meters > 0
                    ? NavigationPrompts.AtDistance(m.Kind, meters, 0, m.Instruction)
                    : NavigationPrompts.Execute(m.Kind, m.Instruction), null, m.Instruction);
                environmentEvents.Add(new(state.Id, "lane-reduction", state.Along, state.EndAlong, meters => Wording(meters).Text)
                    { Speech = meters => Wording(meters).Content });
                continue;
            }
            events.Add(new(state.Id,state.Along,m.Instruction??NavigationPrompts.Action(m.Kind)){SpeechSequenceId=sequence});
            if(m.IsMainRoadContinuation&&m.ForkInstruction?.Silent==true)
            {
                // Later map facts can prove a previously generic fork to be a
                // deceleration-lane split. Close its series, including queued audio.
                sequences[sequence]=(state.EndAlong,true);
                continue;
            }
            if(!sequences.TryGetValue(sequence,out var previousSequence)||previousSequence.End is null)
                sequences[sequence]=(state.EndAlong,false);
            bool silent=m.AnnouncementMode==NavigationAnnouncementMode.Silent;
            if(m.Kind==ManeuverKind.Straight||m.IsMainRoadContinuation)continue;
            // Execution-only points belong to a component's ongoing series, not
            // a fresh action after its end. Only independent component actions
            // become predecessors; a child does not wait for its own parent to end.
            NavigationActionVisit? predecessor=ordered.Take(i).LastOrDefault(p=>IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly
                &&(!m.ExecutionOnly||m.JunctionId is null||p.Maneuver.JunctionId!=m.JunctionId));
            // A newly known decision takes ownership of the same physical stretch.
            // Keep its normal distance/execution series; withdraw the old unknown
            // wording rather than letting map-window retention resurrect it.
            if(!m.ExecutionOnly&&IsNavigationAction(m)&&state.EndAlong is not null)
                replacedSequences.Add(ContinuationId(predecessor));
            NavigationBriefing.Place(state, predecessor, playerAlong, initialBoundaryAlong);
            var preview = NavigationSpeechStages.Preview(state);
            int? firstStage = preview.FirstStage;
            const int countStage=200;
            bool hasCountStage=UsesJunctionOrdinal(m)&&(firstStage is null||firstStage>=countStage);
            double? countAlong=state.BriefingAlong is {} first?firstStage==countStage?first:Math.Max(first,state.Along-countStage):null;
            var countedSites=hasCountStage&&countAlong is {} countPoint
                ?JunctionSpeechPlanner.CountedStraights(sites,countPoint,state.Along,m.JunctionId??state.Id):[];
            foreach(var site in countedSites)counted.Add(site.Id);
            double? earlyAlong=state.BriefingAlong is {} discovered?firstStage==500?discovered:Math.Max(discovered,state.Along-500):null;
            var earlySites=UsesPassageHelpers(m)&&earlyAlong is {} earlyPoint
                ?JunctionSpeechPlanner.CountedStraights(sites,earlyPoint,
                    hasCountStage?countAlong!.Value:state.Along,m.JunctionId??state.Id):[];
            foreach(var site in earlySites)counted.Add(site.Id);
            var targetSide=NavigationManeuverDirections.Side(m);
            if(state.BriefingAlong is {} earliest)auxiliaries.AddRange(JunctionSpeechPlanner.Current(state.Id,earliest,earlySites,targetSide,active,
                state.BriefingStrict));
            if(countAlong is {} at)auxiliaries.AddRange(JunctionSpeechPlanner.Numbered(state.Id,at,countedSites,targetSide,active,
                state.BriefingStrict&&at==state.BriefingAlong));
            int ordinal=countedSites.Length==0?0:countedSites.Length+1;
            state.OrdinalCountAlong = hasCountStage ? countAlong : null;
            state.JunctionOrdinal = ordinal > 1 ? ordinal : null;
            NavigationSpeechStages.Add(state, preview, ordinal, countStage, active, silent, triggers);
        }
        if(confirmedContinuation)
        {
            // Plan the final visible straight stretch now, including its future predecessor end.
            var previous=ordered.LastOrDefault(p=>IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly);
            string id=ContinuationId(previous);
            double? anchor=previous?.EndAlong??(previous is null?initialBoundaryAlong??origin:null);
            if(anchor is {} start&&confirmedContinuationEndAlong is {} finish&&finish>start)
            {
                sequences[id]=(finish,false);
                events.Add(new(id,start,"Continue on the current road"));
                triggers.Add(new(id+":overview",id,SpeechTriggerKind.Overview,start,NavigationPrompts.Continue()){Content=SpeechTemplates.ContinueUntilPrompt.Instance.Create().Content,Enabled=active});
            }
        }
        var dense=JunctionSpeechPlanner.Dense(sites,counted,active,initialBoundaryAlong).ToArray();
        foreach(var state in ordered)
        {
            string id="straight-chain:"+state.Id;
            int index=Array.FindIndex(dense,s=>s.Id==id);
            if(index>=0)
            {
                var summary=dense[index];
                // A missing end may make an otherwise known chain publishable
                // only after its fixed point. Consume that missed point silently
                // in the existing ledger, rather than catching up its speech.
                if(state.DenseSummary?.Triggers.Any(t=>!t.Silent)!=true&&summary.Triggers.Any(t=>t.AlongMeters<playerAlong))
                    dense[index]=summary.MapTriggers(t=>t with{Silent=true});
                state.DenseSummary=dense[index];
            }
            else if(state.DenseSummary is {} oldSummary)
            {
                auxiliaries.Add(new(id,oldSummary.End,[new(id,state.Along,"Dense straight guidance was superseded by a junction count")],[],ended:true));
                state.DenseSummary=null;
            }
        }
        auxiliaries.AddRange(dense);
        if(replaceRoute)environment.Reconcile(environmentEvents.Select(e=>e.Id).ToHashSet(StringComparer.Ordinal),playerAlong,scheduler,source);
        var environmental=environment.Build(source,playerAlong,environmentEvents,scheduler,active);
        var complete=events.GroupBy(e=>e.SequenceId).Where(g=>sequences.TryGetValue(g.Key,out var end)&&end.End is not null)
            .Select(g=>new SpeechSequence(g.Key,new RouteSpeechEnd(sequences[g.Key].End!.Value),g.ToArray(),
                triggers.Where(t=>g.Any(e=>e.Id==t.EventId)).ToArray(),sequences[g.Key].Ended)).ToArray();
        // The adjoining wording depends on the actual first briefing chosen for both actions.
        complete = NavigationSpeechTransitions.Apply(ordered, complete, auxiliaries, playerAlong);
        return new(source,sessionId,routeRevision,playerAlong,active,observedAt,[..complete,..auxiliaries,..environmental.Sequences])
            {PrepareWhileInactive=active,CoordinateFrame=coordinateFrame,ReplacedSequenceIds=replacedSequences.ToArray(),
                ActionPlanning=ordered.Select(DescribePlanning).ToArray(),
                DeferredEventIds=ordered.Where(visit => visit.PredecessorId is not null
                    && (visit.BriefingReason == NavigationBriefingReason.WaitingForPreviousExit
                        || visit.BriefingStrict && visit.BriefingAlong >= playerAlong)).Select(visit => visit.Id).ToArray()};
    }
    private NavigationActionPlanning DescribePlanning(NavigationActionVisit visit)
    {
        var preview = NavigationSpeechStages.Preview(visit);
        var reason = visit.BoundaryOnly ? NavigationBriefingReason.PassageOnly : visit.Maneuver.AnnouncementMode == NavigationAnnouncementMode.DistancePreview
            ? NavigationBriefingReason.EnvironmentPreview
            : visit.Maneuver.Kind == ManeuverKind.Straight || visit.Maneuver.IsMainRoadContinuation
                ? NavigationBriefingReason.PassageOnly : visit.BriefingReason;
        return new(visit.Id, visits.SequenceId(visit), visit.Maneuver.Kind,
            visit.DiscoveredAlong, visit.EntryAlong, visit.Along, visit.EndAlong, visit.Approach, visit.PredecessorId,
            visit.BriefingAlong, visit.BriefingStrict, reason, preview.FirstStage, preview.SpokenMeters)
        {
            JunctionId = visit.Maneuver.JunctionId, EntryEdgeId = visit.Maneuver.EntryId, ExitEdgeId = visit.Maneuver.ExitId,
            OrdinalCountAlong = visit.OrdinalCountAlong, JunctionOrdinal = visit.JunctionOrdinal
        };
    }

    /// <summary>Ordinary decisions share one chain; environment and proven main-road continuations do not block it.</summary>
    public static bool IsNavigationAction(NavigationManeuver m)=>m.Kind!=ManeuverKind.Straight&&m.AnnouncementMode==NavigationAnnouncementMode.Normal&&!m.IsMainRoadContinuation;
    // Actual junction passages remain useful before non-junction destinations;
    // only a driving decision can itself be numbered as the target junction.
    private static bool UsesPassageHelpers(NavigationManeuver m)=>IsNavigationAction(m)&&!m.ExecutionOnly;
    private static bool UsesJunctionOrdinal(NavigationManeuver m)=>UsesPassageHelpers(m)&&m.UseJunctionOrdinal&&NavigationPrompts.CanUseJunctionOrdinal(m.Kind);
    private string ContinuationId(NavigationActionVisit? previous)=>"continuation:"+(previous is null?"origin"+visits.FrameSuffix():visits.SequenceId(previous));
}
