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
        IReadOnlyList<NavigationManeuver>? passageConstraints=null,
        IReadOnlyList<NavigationUnresolvedSpan>? unresolvedSpans=null,double? confirmedRouteEndAlong=null,bool routeEndKnown=false)
    {
        if(session!=sessionId||frame!=coordinateFrame){Reset();session=sessionId;frame=coordinateFrame;visits.Reset(frame);}
        origin ??= playerAlong;
        var replacedSequences = new HashSet<string>(StringComparer.Ordinal);
        var visitsOnRoute=visits.Align(playerAlong,maneuvers,replaceRoute,sdkRouteGeneration,source,scheduler,replacedSequences,passageConstraints??[]);
        var ordered=confirmedRouteEndAlong is {} routeEnd
            ?visitsOnRoute.Where(visit=>visit.Along<=routeEnd+.0001&&(visit.EndAlong??visit.Along)<=routeEnd+.0001).ToArray()
            :visitsOnRoute;
        var pending=unresolvedSpans?.Where(span=>span.NeedsMapObjects)
            .MinBy(span=>span.StartMeters);
        bool orderedPlanning=confirmedRouteEndAlong.HasValue||pending is not null;
        bool HasEvidence(NavigationActionVisit visit)=>pending is null||visit.Along<pending.StartMeters
            || visit.Maneuver.AnnouncementMode==NavigationAnnouncementMode.SilentPassage&&visit.EndAlong<=pending.StartMeters;
        var known=ordered.TakeWhile(HasEvidence).ToArray();
        var waiting=new Dictionary<string,NavigationBriefingReason>(StringComparer.Ordinal);
        foreach(var state in ordered.Skip(known.Length))waiting[state.Id]=NavigationBriefingReason.WaitingForActionEvidence;
        // Establish the next action's briefing from its geometry and predecessor.
        // Finalizing the next action's own series is a separate step.
        var previousByAction=new Dictionary<string,NavigationActionVisit?>(StringComparer.Ordinal);
        for(int i=0;i<known.Length;i++)
        {
            var state=known[i];
            var action=state.Maneuver;
            if(state.BoundaryOnly||action.Kind==ManeuverKind.Straight||action.IsMainRoadContinuation
                ||action.AnnouncementMode is NavigationAnnouncementMode.SilentPassage or NavigationAnnouncementMode.DistancePreview)continue;
            // Execution-only points stay in their parent's series.
            var previous=known.Take(i).LastOrDefault(visit=>IsNavigationAction(visit.Maneuver)&&!visit.Maneuver.ExecutionOnly
                &&(!action.ExecutionOnly||action.JunctionId is null||visit.Maneuver.JunctionId!=action.JunctionId));
            previousByAction.Add(state.Id,previous);
            NavigationBriefing.Place(state,previous,playerAlong,initialBoundaryAlong);
        }
        if(orderedPlanning)
        {
            double knownThrough=Math.Min(pending?.StartMeters??double.PositiveInfinity,confirmedRouteEndAlong??double.PositiveInfinity);
            bool previousWaiting=false;
            for(int i=0;i<known.Length;i++)
            {
                var state=known[i];
                var action=state.Maneuver;
                if(state.EndAlong<playerAlong)continue;
                if(previousWaiting)
                {
                    waiting[state.Id]=NavigationBriefingReason.WaitingForPreviousPlan;
                    continue;
                }
                if(!IsNavigationAction(action)||state.BoundaryOnly||action.ExecutionOnly
                    ||action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage)continue;
                var next=known.Skip(i+1).FirstOrDefault(visit=>IsNavigationAction(visit.Maneuver));
                if(state.EndAlong is null || !NavigationSpeechTransitions.KnowsFollowingWording(state,next,knownThrough,routeEndKnown&&pending is null))
                {
                    waiting[state.Id]=NavigationBriefingReason.WaitingForCombination;
                    previousWaiting=true;
                }
            }
        }
        var sites=known.Select(p=>new JunctionSpeechSite(p.Id,p.Maneuver.JunctionId??p.Id,p.Along,p.EndAlong,p.DiscoveredAlong,
            p.Maneuver.Kind==ManeuverKind.Straight,p.Maneuver.IsMinorStraight&&p.Maneuver.JunctionKind==NavigationJunctionKind.Ordinary,
            IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly,p.Maneuver.StraightExitSides)).ToArray();
        var auxiliaries=new List<SpeechSequence>();
        var candidateAssists=new List<(string Owner,SpeechSequence Sequence)>();
        var events=new List<GuidanceEvent>();var triggers=new List<SpeechTrigger>();
        var environmentEvents=new List<EnvironmentPreviewEvent>();
        var sequences=new Dictionary<string,double?>(StringComparer.Ordinal);
        foreach(var state in known)
        {
            var m=state.Maneuver;
            bool finalized=!waiting.ContainsKey(state.Id);
            if (state.BoundaryOnly) continue;
            string sequence=visits.SequenceId(state);
            if(scheduler.IsConsumed(source,SpeechSequence.EndTriggerId(sequence)))continue;
            if(m.AnnouncementMode==NavigationAnnouncementMode.DistancePreview)
            {
                if(!finalized)continue;
                SpeechUtterance Wording(int meters) => NavigationAudioWording.Bind(meters > 0
                    ? NavigationPrompts.AtDistance(m.Kind, meters, 0, m.Instruction)
                    : NavigationPrompts.Execute(m.Kind, m.Instruction), null, m.Instruction);
                environmentEvents.Add(new(state.Id, "lane-reduction", state.Along, state.EndAlong, meters => Wording(meters).Text)
                    { Speech = meters => Wording(meters).Content });
                continue;
            }
            if(finalized)
            {
                events.Add(new(state.Id,state.Along,m.Instruction??NavigationPrompts.Action(m.Kind)){SpeechSequenceId=sequence});
                if(!sequences.TryGetValue(sequence,out var previousEnd)||previousEnd is null)
                    sequences[sequence]=state.EndAlong;
            }
            bool silent=m.AnnouncementMode==NavigationAnnouncementMode.Silent;
            if(m.Kind==ManeuverKind.Straight||m.IsMainRoadContinuation||m.AnnouncementMode==NavigationAnnouncementMode.SilentPassage)continue;
            if(m.Kind==ManeuverKind.ChooseLanes && unresolvedSpans?.Any(span=>
                state.EntryAlong>=span.StartMeters && state.EntryAlong<span.EndMeters)==true)continue;
            var predecessor=previousByAction.GetValueOrDefault(state.Id);
            // A newly known decision takes ownership of the same physical stretch.
            // Keep its normal distance/execution series; withdraw the old unknown
            // wording rather than letting map-window retention resurrect it.
            if(finalized&&!m.ExecutionOnly&&IsNavigationAction(m)&&state.EndAlong is not null)
                replacedSequences.Add(ContinuationId(predecessor));
            var preview = NavigationSpeechStages.Preview(state);
            int? firstStage = preview.FirstStage;
            const int countStage=200;
            bool hasCountStage=UsesJunctionOrdinal(m)&&(firstStage is null||firstStage>=countStage);
            double? countAlong=state.BriefingAlong is {} first?firstStage==countStage?first:Math.Max(first,state.Along-countStage):null;
            var countedSites=hasCountStage&&countAlong is {} countPoint
                ?JunctionSpeechPlanner.CountedStraights(sites,countPoint,state.Along,m.JunctionId??state.Id):[];
            double? earlyAlong=state.BriefingAlong is {} discovered?firstStage==500?discovered:Math.Max(discovered,state.Along-500):null;
            var earlySites=UsesPassageHelpers(m)&&earlyAlong is {} earlyPoint
                ?JunctionSpeechPlanner.CountedStraights(sites,earlyPoint,
                    hasCountStage?countAlong!.Value:state.Along,m.JunctionId??state.Id):[];
            var targetSide=NavigationManeuverDirections.Side(m);
            if(state.BriefingAlong is {} earliest)candidateAssists.AddRange(JunctionSpeechPlanner.Current(state.Id,earliest,earlySites,targetSide,active,
                state.BriefingStrict).Select(assist=>(state.Id,assist)));
            if(countAlong is {} at)candidateAssists.AddRange(JunctionSpeechPlanner.Numbered(state.Id,at,countedSites,targetSide,active,
                state.BriefingStrict&&at==state.BriefingAlong).Select(assist=>(state.Id,assist)));
            int ordinal=countedSites.Length==0?0:countedSites.Length+1;
            state.OrdinalCountAlong = hasCountStage ? countAlong : null;
            state.JunctionOrdinal = ordinal > 1 ? ordinal : null;
            if(finalized)NavigationSpeechStages.Add(state, preview, ordinal, countStage, active, silent, triggers);
        }
        auxiliaries.AddRange(candidateAssists.Where(assist=>!waiting.ContainsKey(assist.Owner)).Select(assist=>assist.Sequence));
        if(confirmedContinuation&&waiting.Count==0&&pending is null)
        {
            // Plan the final visible straight stretch now, including its future predecessor end.
            var previous=ordered.LastOrDefault(p=>IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly);
            string id=ContinuationId(previous);
            double? anchor=previous?.EndAlong??(previous is null?initialBoundaryAlong??origin:null);
            if(anchor is {} start&&confirmedContinuationEndAlong is {} finish&&finish>start)
            {
                sequences[id]=finish;
                events.Add(new(id,start,"Continue on the current road"));
                triggers.Add(new(id+":overview",id,SpeechTriggerKind.Overview,start,NavigationPrompts.Continue()){Content=SpeechTemplates.ContinueUntilPrompt.Instance.Create().Content,Enabled=active});
            }
        }
        var dense=JunctionSpeechPlanner.Dense(sites.TakeWhile(site=>!waiting.ContainsKey(site.Id)).ToArray(),active,initialBoundaryAlong).ToArray();
        foreach(var state in ordered)
        {
            string id="straight-chain:"+state.Id;
            int index=Array.FindIndex(dense,s=>s.Id==id);
            bool queued=scheduler.Disposition(source,id+":overview")==TriggerDisposition.Queued;
            if(queued && state.DenseSummary is {} published)
            {
                // Once queued, a dense summary keeps the end of the chain it announced.
                if(index>=0)dense[index]=published;
                else auxiliaries.Add(new(id,published.End,published.Events,[]));
            }
            else if(index>=0)
            {
                var summary=dense[index];
                // Discovery after the fixed point never catches up the summary.
                if(state.DenseSummary?.Triggers.Any(t=>!t.Silent)!=true&&summary.Triggers.Any(t=>t.AlongMeters<playerAlong))
                    dense[index]=summary.MapTriggers(t=>t with{Silent=true});
                state.DenseSummary=dense[index];
            }
            else if(state.DenseSummary is not null)
            {
                if(!scheduler.IsConsumed(source,SpeechSequence.EndTriggerId(id)))replacedSequences.Add(id);
                state.DenseSummary=null;
            }
        }
        auxiliaries.AddRange(dense);
        if(replaceRoute)environment.Reconcile(environmentEvents.Select(e=>e.Id).ToHashSet(StringComparer.Ordinal),playerAlong,scheduler,source);
        var environmental=environment.Build(source,playerAlong,environmentEvents,scheduler,active);
        var complete=events.GroupBy(e=>e.SequenceId).Where(g=>sequences.TryGetValue(g.Key,out var end)&&end is not null)
            .Select(g=>new SpeechSequence(g.Key,new RouteSpeechEnd(sequences[g.Key]!.Value),g.ToArray(),
                triggers.Where(t=>g.Any(e=>e.Id==t.EventId)).ToArray())).ToArray();
        // The adjoining wording depends on the actual first briefing chosen for both actions.
        complete = NavigationSpeechTransitions.Apply(known, complete, candidateAssists.Select(assist=>assist.Sequence).ToArray());
        return new(source,sessionId,routeRevision,playerAlong,active,observedAt,[..complete,..auxiliaries,..environmental.Sequences])
            {PrepareWhileInactive=active,CoordinateFrame=coordinateFrame,ReplacedSequenceIds=replacedSequences.ToArray(),
                ActionPlanning=ordered.Select(visit=>DescribePlanning(visit,waiting.TryGetValue(visit.Id,out var reason)?reason:null)).ToArray(),
                ConfirmedRouteEndAlong=confirmedRouteEndAlong,
                UnplannedActionIds=waiting.Keys.ToArray(),
                DeferredEventIds=ordered.Where(visit => visit.PredecessorId is not null
                    && (visit.BriefingReason == NavigationBriefingReason.WaitingForPreviousExit
                        || visit.BriefingStrict && visit.BriefingAlong >= playerAlong)).Select(visit => visit.Id).ToArray()};
    }
    private NavigationActionPlanning DescribePlanning(NavigationActionVisit visit,NavigationBriefingReason? waiting)
    {
        var preview = NavigationSpeechStages.Preview(visit);
        var reason = waiting ?? (visit.BoundaryOnly || visit.Maneuver.AnnouncementMode==NavigationAnnouncementMode.SilentPassage
            || visit.Maneuver.Kind==ManeuverKind.Straight || visit.Maneuver.IsMainRoadContinuation
            ? NavigationBriefingReason.PassageOnly : visit.Maneuver.AnnouncementMode==NavigationAnnouncementMode.DistancePreview
                ? NavigationBriefingReason.EnvironmentPreview : visit.BriefingReason);
        return new(visit.Id, visits.SequenceId(visit), visit.Maneuver.Kind,
            visit.DiscoveredAlong, visit.EntryAlong, visit.Along, visit.EndAlong, visit.Approach, visit.PredecessorId,
            visit.BriefingAlong, visit.BriefingStrict, reason, preview.FirstStage, preview.SpokenMeters)
        {
            JunctionId = visit.Maneuver.JunctionId, EntryEdgeId = visit.Maneuver.EntryId, ExitEdgeId = visit.Maneuver.ExitId,
            OrdinalCountAlong = visit.OrdinalCountAlong, JunctionOrdinal = visit.JunctionOrdinal
        };
    }

    /// <summary>Ordinary decisions share one chain; environment and proven main-road continuations do not block it.</summary>
    public static bool IsNavigationAction(NavigationManeuver m)=>m.Kind!=ManeuverKind.Straight&&m.AnnouncementMode is NavigationAnnouncementMode.Normal or NavigationAnnouncementMode.SilentPassage&&!m.IsMainRoadContinuation;
    // Actual junction passages remain useful before non-junction destinations;
    // only a driving decision can itself be numbered as the target junction.
    private static bool UsesPassageHelpers(NavigationManeuver m)=>IsNavigationAction(m)&&!m.ExecutionOnly;
    private static bool UsesJunctionOrdinal(NavigationManeuver m)=>UsesPassageHelpers(m)&&m.UseJunctionOrdinal&&NavigationPrompts.CanUseJunctionOrdinal(m.Kind);
    private string ContinuationId(NavigationActionVisit? previous)=>"continuation:"+(previous is null?"origin"+visits.FrameSuffix():visits.SequenceId(previous));
}
