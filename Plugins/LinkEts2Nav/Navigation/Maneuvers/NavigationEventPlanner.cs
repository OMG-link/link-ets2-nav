namespace LinkEts2Nav.Core.Guidance;

/// <summary>Places speech on the route when actions are discovered, never when they become current.</summary>
public sealed class NavigationEventPlanner(string source = "navigation")
{
    private readonly NavigationActionVisits visits = new();
    private readonly EnvironmentPreviewPlanner environment=new();
    private readonly NavigationSpeechTransitions transitions=new();
    private readonly HashSet<(string Id,long Ordinal)> finalizedOccurrences=[];
    private readonly Dictionary<string,PreparedAction> preparedActions=new(StringComparer.Ordinal);
    private Dictionary<string,PreparedPassages> preparedPassages=new(StringComparer.Ordinal);
    private Dictionary<string,JunctionSpeechSite> straightSites=new(StringComparer.Ordinal);
    private Dictionary<string,SpeechSequence> publishedSequences=new(StringComparer.Ordinal);
    internal IReadOnlyList<string> RebuiltSpeechActionIds { get; private set; }=[];
    internal IReadOnlyList<string> RebuiltPassageActionIds { get; private set; }=[];
    private sealed record StageInput(NavigationManeuver Wording,double Along,double? End,double? Briefing,bool Strict,bool Active);
    private sealed record PreparedAction(StageInput Input,int Ordinal,SpeechTrigger[] Triggers);
    private sealed record PassageInput(string PhysicalId,double Along,double Briefing,bool Strict,bool Active,
        NavigationSide Side,double Early,double? Count);
    private sealed record PreparedPassages(PassageInput Input,int Ordinal,SpeechSequence[] Sequences);
    private readonly Dictionary<string,NavigationActionPlanning> publishedActions=new(StringComparer.Ordinal);
    private string? session, frame;
    private double? origin;
    private long? continuity;
    internal bool CanContinue(string sessionId,string coordinateFrame,long generation)
        =>session==sessionId&&frame==coordinateFrame&&continuity==generation;
    internal bool HasPublished(string sessionId,long generation)
        =>session==sessionId&&continuity==generation&&publishedSequences.Values.Any(s=>!IsTemporary(s.Id));
    internal static bool IsTemporary(string id)=>id.StartsWith("continuation:",StringComparison.Ordinal);
    internal bool IsFinalized(string id,long ordinal)=>finalizedOccurrences.Contains((id,ordinal));
    internal bool IsFinalized(NavigationManeuver action)
        =>action.PlanningVisitOrdinal is {} ordinal&&finalizedOccurrences.Contains((action.Id,ordinal));
    internal void ResumeAfterFerry(string nextSession) => session = nextSession;

    internal void RefreshSpeechWording(Func<SpeechUtterance, SpeechUtterance> select, Func<PlaceSpeechValue, bool>? canSpeak)
    {
        visits.RefreshDestination(canSpeak);
        foreach (string key in publishedSequences.Keys.ToArray())
            publishedSequences[key] = publishedSequences[key].RewordPlaceNames(select);
    }
    public void Reset(){visits.Reset(null);environment.Reset();transitions.Reset();preparedActions.Clear();preparedPassages.Clear();straightSites.Clear();finalizedOccurrences.Clear();publishedSequences.Clear();publishedActions.Clear();session=frame=null;origin=null;continuity=null;}

    public GuidanceSourcePlan Build(string sessionId,DateTimeOffset observedAt,
        double playerAlong,IReadOnlyList<NavigationManeuver> maneuvers,bool active,bool deferred,
        bool confirmedContinuation,SpeechTriggerScheduler scheduler,string? coordinateFrame=null,
        double? initialBoundaryAlong=null,bool replaceRoute=false,double? confirmedContinuationEndAlong=null,long? sdkRouteGeneration=null,
        IReadOnlyList<NavigationManeuver>? passageConstraints=null,
        IReadOnlyList<NavigationUnresolvedSpan>? unresolvedSpans=null,double? confirmedRouteEndAlong=null,bool routeEndKnown=false)
    {
        var actions=ConfirmActions(sessionId,playerAlong,maneuvers,scheduler,coordinateFrame,initialBoundaryAlong,replaceRoute,
            sdkRouteGeneration,passageConstraints,unresolvedSpans,confirmedRouteEndAlong,routeEndKnown,false);
        return Publish(actions,sessionId,observedAt,playerAlong,active,confirmedContinuation,scheduler,
            coordinateFrame,initialBoundaryAlong,replaceRoute,confirmedContinuationEndAlong,unresolvedSpans,confirmedRouteEndAlong,false);
    }

    internal sealed record ConfirmedIncrement(NavigationActionVisit[] Actions,NavigationActionVisit? FollowingWording,
        IReadOnlyDictionary<string,NavigationActionVisit?> Predecessors,
        NavigationActionVisit[] JunctionEvidence,HashSet<string> ReplacedSequences,double? ResumeAlong,
        double KnownThrough,bool RouteEndKnown);

    internal ConfirmedIncrement ConfirmIncrement(string sessionId,double playerAlong,IReadOnlyList<NavigationManeuver> evidence,
        SpeechTriggerScheduler scheduler,string coordinateFrame,double? initialBoundaryAlong,long generation,
        IReadOnlyList<NavigationManeuver> passageConstraints,IReadOnlyList<NavigationUnresolvedSpan> unresolvedSpans,
        double confirmedRouteEndAlong,bool routeEndKnown)
    {
        if(!CanContinue(sessionId,coordinateFrame,generation))
            throw new NavigationContractException("A speech plan increment requires the same navigation route and progress frame.");
        return ConfirmActions(sessionId,playerAlong,evidence,scheduler,coordinateFrame,initialBoundaryAlong,false,generation,
            passageConstraints,unresolvedSpans,confirmedRouteEndAlong,routeEndKnown,true);
    }

    internal GuidanceSourcePlan Continue(ConfirmedIncrement increment,string sessionId,DateTimeOffset observedAt,
        double playerAlong,bool active,bool confirmedContinuation,SpeechTriggerScheduler scheduler,string coordinateFrame,
        double? initialBoundaryAlong,double? confirmedContinuationEndAlong,IReadOnlyList<NavigationUnresolvedSpan> unresolvedSpans,
        double confirmedRouteEndAlong)
        =>Publish(increment,sessionId,observedAt,playerAlong,active,confirmedContinuation,scheduler,coordinateFrame,
            initialBoundaryAlong,false,confirmedContinuationEndAlong,unresolvedSpans,confirmedRouteEndAlong,true);

    private ConfirmedIncrement ConfirmActions(string sessionId,double playerAlong,IReadOnlyList<NavigationManeuver> maneuvers,
        SpeechTriggerScheduler scheduler,string? coordinateFrame,double? initialBoundaryAlong,bool replaceRoute,
        long? sdkRouteGeneration,IReadOnlyList<NavigationManeuver>? passageConstraints,
        IReadOnlyList<NavigationUnresolvedSpan>? unresolvedSpans,double? confirmedRouteEndAlong,bool routeEndKnown,bool continuing)
    {
        if(session!=sessionId||frame!=coordinateFrame){Reset();session=sessionId;frame=coordinateFrame;visits.Reset(frame);}
        origin ??= playerAlong;
        var replacedSequences = new HashSet<string>(StringComparer.Ordinal);
        continuity=sdkRouteGeneration;
        var visitsOnRoute=visits.Align(playerAlong,maneuvers,replaceRoute,sdkRouteGeneration,source,scheduler,
            replacedSequences,passageConstraints??[],continuing);
        bool Locked(NavigationActionVisit visit)=>continuing&&visit.Finalized;
        var ordered=confirmedRouteEndAlong is {} routeEnd
            ?visitsOnRoute.Where(visit=>visit.Along<=routeEnd+.0001&&(visit.EndAlong??visit.Along)<=routeEnd+.0001).ToArray()
            :visitsOnRoute;
        var pending=unresolvedSpans?.MinBy(span=>span.StartMeters);
        bool orderedPlanning=confirmedRouteEndAlong.HasValue||pending is not null;
        bool HasEvidence(NavigationActionVisit visit)=>pending is null||visit.Along<pending.StartMeters
            &&(visit.EndAlong is null||visit.EndAlong<=pending.StartMeters)
            || visit.Maneuver.AnnouncementMode==NavigationAnnouncementMode.SilentPassage&&visit.EndAlong<=pending.StartMeters;
        var known=ordered.Where(HasEvidence).ToArray();
        double? resumeAlong=pending?.StartMeters;
        int confirmedCount=known.Length;
        // Establish the next action's briefing from its geometry and predecessor.
        // Finalizing the next action's own series is a separate step.
        var previousByAction=new Dictionary<string,NavigationActionVisit?>(StringComparer.Ordinal);
        for(int i=0;i<known.Length;i++)
        {
            var state=known[i];
            var action=state.Maneuver;
            if(Locked(state)||state.BoundaryOnly||action.Kind==ManeuverKind.Straight||action.IsMainRoadContinuation
                ||action.AnnouncementMode is NavigationAnnouncementMode.SilentPassage or NavigationAnnouncementMode.DistancePreview)continue;
            if(action.SdkPassageEnd is not null)
            {
                state.BriefingAlong=state.Along;
                state.BriefingReason=NavigationBriefingReason.ConfirmedPosition;
                continue;
            }
            // Execution-only points stay in their parent's series.
            var previous=known.Take(i).LastOrDefault(visit=>IsNavigationAction(visit.Maneuver)&&!visit.Maneuver.ExecutionOnly
                &&visit.Maneuver.SdkPassageEnd is null
                &&(!action.ExecutionOnly||action.JunctionId is null||visit.Maneuver.JunctionId!=action.JunctionId));
            previousByAction.Add(state.Id,previous);
            NavigationBriefing.Place(state,previous,playerAlong,initialBoundaryAlong);
        }
        double knownThrough=Math.Min(pending?.StartMeters??double.PositiveInfinity,confirmedRouteEndAlong??double.PositiveInfinity);
        if(orderedPlanning)
        {
            for(int i=0;i<known.Length;i++)
            {
                var state=known[i];
                var action=state.Maneuver;
                if(Locked(state)||state.EndAlong<playerAlong)continue;
                if(!IsNavigationAction(action)||state.BoundaryOnly||action.ExecutionOnly
                    ||action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage)continue;
                var next=known.Skip(i+1).FirstOrDefault(visit=>IsNavigationAction(visit.Maneuver));
                if(state.EndAlong is null&&action.SdkPassageEnd is null || !NavigationSpeechTransitions.KnowsFollowingWording(state,next,knownThrough,routeEndKnown&&pending is null))
                {
                    resumeAlong=state.EntryAlong??state.Along;
                    confirmedCount=i;
                    break;
                }
            }
        }
        var confirmed=known.Take(confirmedCount).ToArray();
        var confirmedIds=confirmed.Select(visit=>visit.Id).ToHashSet(StringComparer.Ordinal);
        if(orderedPlanning)
        {
            // A known straight passage remains structural evidence while a later action's
            // wording is pending. Unconfirmed navigation actions are still discarded.
            var retainedStraights=known.Where(visit=>visit.Maneuver.Kind==ManeuverKind.Straight)
                .Select(visit=>visit.Id).ToHashSet(StringComparer.Ordinal);
            var unconfirmed=visitsOnRoute.Where(visit=>!visit.Finalized&&!confirmedIds.Contains(visit.Id)&&!retainedStraights.Contains(visit.Id))
                .Select(visit=>visit.Id).ToHashSet(StringComparer.Ordinal);
            visits.Discard(unconfirmed);
        }
        var followingWording=known.Skip(confirmedCount).FirstOrDefault(visit=>IsNavigationAction(visit.Maneuver));
        var predecessors=previousByAction.Where(item=>confirmedIds.Contains(item.Key)).ToDictionary();
        return new(confirmed,followingWording,predecessors,known,replacedSequences,resumeAlong,knownThrough,routeEndKnown&&pending is null);
    }

    private GuidanceSourcePlan Publish(ConfirmedIncrement increment,string sessionId,DateTimeOffset observedAt,
        double playerAlong,bool active,bool confirmedContinuation,SpeechTriggerScheduler scheduler,string? coordinateFrame,
        double? initialBoundaryAlong,bool replaceRoute,double? confirmedContinuationEndAlong,
        IReadOnlyList<NavigationUnresolvedSpan>? unresolvedSpans,double? confirmedRouteEndAlong,bool continuing)
    {
        var confirmed=increment.Actions;
        var replacedSequences=increment.ReplacedSequences;
        bool Locked(NavigationActionVisit visit)=>continuing&&visit.Finalized;
        var retained=continuing?publishedSequences.Values.Where(sequence=>!IsTemporary(sequence.Id))
            .ToDictionary(sequence=>sequence.Id,StringComparer.Ordinal):new Dictionary<string,SpeechSequence>(StringComparer.Ordinal);
        var sites=increment.JunctionEvidence.Select(p=>new JunctionSpeechSite(p.Id,p.Maneuver.JunctionId??p.Id,p.Along,p.EndAlong,p.DiscoveredAlong,
            p.Maneuver.Kind==ManeuverKind.Straight,p.Maneuver.IsMinorStraight&&p.Maneuver.JunctionKind==NavigationJunctionKind.Ordinary,
            IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly,p.Maneuver.StraightExitSides,p.Maneuver.StraightExitSidesPending)).ToArray();
        var nextStraightSites=sites.Where(site=>site.Straight&&!site.Minor).ToDictionary(site=>site.Id,StringComparer.Ordinal);
        // Compare route-wide evidence once. Only briefing windows containing a changed site need to be scanned again.
        var changedStraightPositions=straightSites.Values.Where(site=>nextStraightSites.GetValueOrDefault(site.Id)!=site)
            .Concat(nextStraightSites.Values.Where(site=>straightSites.GetValueOrDefault(site.Id)!=site))
            .Select(site=>site.Along).Distinct().Order().ToArray();
        straightSites=nextStraightSites;
        var nextPassages=new Dictionary<string,PreparedPassages>(StringComparer.Ordinal);
        var rebuiltPassages=new List<string>();
        var auxiliaries=new List<SpeechSequence>();
        var newlyConfirmed=confirmed.Where(visit=>!Locked(visit)).ToHashSet();
        var rebuiltActions=new HashSet<string>(StringComparer.Ordinal);
        var events=new List<GuidanceEvent>();var triggers=new List<SpeechTrigger>();
        var environmentEvents=new List<EnvironmentPreviewEvent>();
        var sdkEnds=new Dictionary<string,SdkPassageSpeechEnd>(StringComparer.Ordinal);
        var sequences=new Dictionary<string,double?>(StringComparer.Ordinal);
        foreach(var state in increment.JunctionEvidence)
        {
            var m=state.Maneuver;
            if(state.BoundaryOnly)continue;
            bool planAction=newlyConfirmed.Contains(state);
            string sequence=visits.SequenceId(state);
            if(scheduler.IsConsumed(source,SpeechSequence.EndTriggerId(sequence)))continue;
            if(m.AnnouncementMode==NavigationAnnouncementMode.DistancePreview)
            {
                if(!planAction||state.EndAlong is null)continue;
                SpeechUtterance Wording(int meters) => NavigationAudioWording.Bind(meters > 0
                    ? NavigationPrompts.AtDistance(m.Kind, meters, 0, m.Instruction)
                    : NavigationPrompts.Execute(m.Kind, m.Instruction), null, m.Instruction);
                environmentEvents.Add(new(state.Id, "lane-reduction", state.Along, state.EndAlong, meters => Wording(meters).Text)
                    { Speech = meters => Wording(meters).Content });
                continue;
            }
            if(planAction&&!m.StraightExitSidesPending)
            {
                events.Add(new(state.Id,state.Along,m.Instruction??NavigationPrompts.Action(m.Kind)){SpeechSequenceId=sequence});
                if(!sequences.TryGetValue(sequence,out var previousEnd)||previousEnd is null)
                    sequences[sequence]=state.EndAlong;
            }
            if(m.SdkPassageEnd is {} sdkEnd)
            {
                if(planAction)
                {
                    sdkEnds.Add(sequence,sdkEnd);
                    string text=NavigationPrompts.Execute(m.Kind);
                    triggers.Add(new(state.Id+":execute",state.Id,SpeechTriggerKind.Execution,state.Along,text)
                        {Content=NavigationAudioWording.Bind(text).Content,Enabled=active,Priority=0});
                }
                continue;
            }
            bool silent=m.AnnouncementMode==NavigationAnnouncementMode.Silent;
            if(m.Kind==ManeuverKind.Straight||m.IsMainRoadContinuation||m.AnnouncementMode==NavigationAnnouncementMode.SilentPassage)continue;
            if(m.Kind==ManeuverKind.ChooseLanes && unresolvedSpans?.Any(span=>
                state.EntryAlong>=span.StartMeters && state.EntryAlong<span.EndMeters)==true)continue;
            var preview = NavigationSpeechStages.Preview(state);
            int? firstStage = preview.FirstStage;
            const int countStage=200;
            bool hasCountStage=UsesJunctionOrdinal(m)&&(firstStage is null||firstStage>=countStage);
            double? countAlong=state.BriefingAlong is {} first?firstStage==countStage?first:Math.Max(first,state.Along-countStage):null;
            int ordinal=0;
            if(UsesPassageHelpers(m)&&state.BriefingAlong is {} briefing)
            {
                double early=firstStage==500?briefing:Math.Max(briefing,state.Along-500);
                var passageInput=new PassageInput(m.JunctionId??state.Id,state.Along,briefing,state.BriefingStrict,active,
                    NavigationManeuverDirections.Side(m),early,hasCountStage?countAlong:null);
                double start=Math.Min(early,passageInput.Count??early);
                int changed=Array.BinarySearch(changedStraightPositions,start);
                if(changed<0)changed=~changed;
                bool junctionChanged=changed<changedStraightPositions.Length&&changedStraightPositions[changed]<state.Along;
                if(!preparedPassages.TryGetValue(state.Id,out var passages)||passages.Input!=passageInput||junctionChanged)
                {
                    var counted=passageInput.Count is {} countPoint
                        ?JunctionSpeechPlanner.CountedStraights(sites,countPoint,state.Along,passageInput.PhysicalId):[];
                    var earlySites=passageInput.Side!=NavigationSide.None
                        ?JunctionSpeechPlanner.CountedStraights(sites,early,passageInput.Count??state.Along,passageInput.PhysicalId):[];
                    var current=JunctionSpeechPlanner.Current(state.Id,briefing,earlySites,passageInput.Side,active,state.BriefingStrict,retained);
                    var numbered=passageInput.Count is {} at
                        ?JunctionSpeechPlanner.Numbered(state.Id,at,counted,passageInput.Side,active,state.BriefingStrict&&at==briefing,retained):[];
                    passages=new(passageInput,counted.Length==0?0:counted.Length+1,[..current,..numbered]);
                    rebuiltPassages.Add(state.Id);
                }
                nextPassages.Add(state.Id,passages);
                ordinal=passages.Ordinal;
                auxiliaries.AddRange(passages.Sequences);
            }
            if(!planAction)continue;
            // A newly known decision takes ownership of the same physical stretch.
            if(!m.ExecutionOnly&&IsNavigationAction(m)&&state.EndAlong is not null)
                replacedSequences.Add(ContinuationId(increment.Predecessors.GetValueOrDefault(state.Id)));
            var input=new StageInput(state.Wording,state.Along,state.EndAlong,state.BriefingAlong,state.BriefingStrict,active);
            state.OrdinalCountAlong=hasCountStage?countAlong:null;
            state.JunctionOrdinal=ordinal>1?ordinal:null;
            if(!preparedActions.TryGetValue(state.Id,out var prepared)||input!=prepared.Input||ordinal!=prepared.Ordinal)
            {
                var actionTriggers=new List<SpeechTrigger>();
                NavigationSpeechStages.Add(state,preview,ordinal,countStage,active,silent,actionTriggers);
                rebuiltActions.Add(state.Id);
                preparedActions[state.Id]=prepared=new(input,ordinal,actionTriggers.ToArray());
            }
            triggers.AddRange(prepared.Triggers);
        }
        preparedPassages=nextPassages;
        RebuiltPassageActionIds=rebuiltPassages;
        if(confirmedContinuation&&increment.ResumeAlong is null)
        {
            // Plan the final visible straight stretch now, including its future predecessor end.
            var previous=confirmed.LastOrDefault(p=>IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly);
            string id=ContinuationId(previous);
            double? anchor=previous?.EndAlong??(previous is null?initialBoundaryAlong??origin:null);
            if(anchor is {} start&&confirmedContinuationEndAlong is {} finish&&finish>start)
            {
                sequences[id]=finish;
                events.Add(new(id,start,"Continue on the current road"));
                triggers.Add(new(id+":overview",id,SpeechTriggerKind.Overview,start,NavigationPrompts.Continue()){Content=SpeechTemplates.ContinueUntilPrompt.Instance.Create().Content,Enabled=active});
            }
        }
        var dense=JunctionSpeechPlanner.Dense(sites,active,initialBoundaryAlong,increment.KnownThrough,increment.RouteEndKnown).ToArray();
        foreach(var state in increment.JunctionEvidence.Where(visit=>visit.Maneuver.Kind==ManeuverKind.Straight))
        {
            string id="straight-chain:"+state.Id;
            int index=Array.FindIndex(dense,s=>s.Id==id);
            if(retained.ContainsKey(id))continue;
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
        var environmental=environmentEvents.Count==0?new EnvironmentPreviewPlan([])
            :environment.Build(source,playerAlong,environmentEvents,scheduler,active);
        var complete=events.GroupBy(e=>e.SequenceId).Where(g=>sdkEnds.ContainsKey(g.Key)||sequences.TryGetValue(g.Key,out var end)&&end is not null)
            .Select(g=>new SpeechSequence(g.Key,sdkEnds.TryGetValue(g.Key,out var sdkEnd)?sdkEnd:new RouteSpeechEnd(sequences[g.Key]!.Value),g.ToArray(),
                triggers.Where(t=>g.Any(e=>e.Id==t.EventId)).ToArray())).ToArray();
        // The adjoining wording depends on the actual first briefing chosen for both actions.
        NavigationActionVisit[] wording=increment.FollowingWording is {} following?[..confirmed,following]:confirmed;
        complete=transitions.Apply(wording,complete,rebuiltActions);
        foreach(var sequence in complete.Concat(auxiliaries).Concat(environmental.Sequences))
        {
            if(scheduler.IsConsumed(source,SpeechSequence.EndTriggerId(sequence.Id)))continue;
            if(retained.TryGetValue(sequence.Id,out var existing))
            {
                var newEvents=sequence.Events.Where(item=>!existing.Events.Any(old=>old.Id==item.Id)).ToArray();
                if(newEvents.Length>0)
                    throw new NavigationContractException($"Cannot add events to published navigation series {sequence.Id}.");
                continue;
            }
            retained.Add(sequence.Id,publishedSequences.TryGetValue(sequence.Id,out var previous)&&Equivalent(previous,sequence)?previous:sequence);
        }
        var nextSequences=retained.Values.ToArray();
        var finalizedEvents=nextSequences.SelectMany(sequence=>sequence.Events).Select(item=>item.Id).ToHashSet(StringComparer.Ordinal);
        foreach(var visit in confirmed.Where(visit=>!visit.Finalized&&!visit.Maneuver.StraightExitSidesPending&&finalizedEvents.Contains(visit.Id)))
        {
            visit.Finalized=true;
            if(visit.Maneuver.PlanningVisitOrdinal is {} ordinal)finalizedOccurrences.Add((visit.Maneuver.Id,ordinal));
        }
        replacedSequences.ExceptWith(retained.Keys);
        publishedSequences=nextSequences.ToDictionary(sequence=>sequence.Id,StringComparer.Ordinal);
        RebuiltSpeechActionIds=rebuiltActions.ToArray();
        if(!continuing)publishedActions.Clear();
        foreach(var visit in confirmed.Where(visit=>finalizedEvents.Contains(visit.Id)))
            publishedActions.TryAdd(visit.Id,DescribePlanning(visit));
        return new(source,sessionId,playerAlong,active,observedAt,nextSequences)
            {PrepareWhileInactive=active,CoordinateFrame=coordinateFrame,ReplacedSequenceIds=replacedSequences.ToArray(),
                ActionPlanning=publishedActions.Values.OrderBy(action=>action.ActionAlong).ToArray(),
                NavigationContinuityGeneration=continuity,
                ConfirmedRouteEndAlong=confirmedRouteEndAlong,PreservesFinalizedNavigation=continuing,
                NavigationResumeAlong=increment.ResumeAlong,
                DeferredEventIds=confirmed.Where(visit => !publishedActions.ContainsKey(visit.Id)&&visit.PredecessorId is not null
                    && (visit.BriefingReason == NavigationBriefingReason.WaitingForPreviousExit
                        || visit.BriefingStrict && visit.BriefingAlong >= playerAlong)).Select(visit => visit.Id).ToArray()};
    }
    internal static bool Equivalent(SpeechSequence a,SpeechSequence b)
        => a.End==b.End&&a.Ended==b.Ended&&a.Events.SequenceEqual(b.Events)&&a.Triggers.Count==b.Triggers.Count
            &&a.Triggers.Zip(b.Triggers).All(pair=>
                pair.First with{Supersedes=[],Window=null}==pair.Second with{Supersedes=[],Window=null}
                &&pair.First.Supersedes.SequenceEqual(pair.Second.Supersedes)
                &&pair.First.Window==pair.Second.Window);

    private NavigationActionPlanning DescribePlanning(NavigationActionVisit visit)
    {
        var preview = visit.Maneuver.SdkPassageEnd is null?NavigationSpeechStages.Preview(visit):default;
        var reason = visit.BoundaryOnly || visit.Maneuver.AnnouncementMode==NavigationAnnouncementMode.SilentPassage
            || visit.Maneuver.Kind==ManeuverKind.Straight || visit.Maneuver.IsMainRoadContinuation
            ? NavigationBriefingReason.PassageOnly : visit.Maneuver.AnnouncementMode==NavigationAnnouncementMode.DistancePreview
                ? NavigationBriefingReason.EnvironmentPreview : visit.BriefingReason;
        return new(visit.Id, visits.SequenceId(visit), visit.Maneuver.Kind,
            visit.DiscoveredAlong, visit.EntryAlong, visit.Along, visit.EndAlong, visit.Approach, visit.PredecessorId,
            visit.BriefingAlong, visit.BriefingStrict, reason, preview.FirstStage, preview.SpokenMeters)
        {
            JunctionId = visit.Maneuver.JunctionId, EntryEdgeId = visit.Maneuver.EntryId, ExitEdgeId = visit.Maneuver.ExitId,
            OrdinalCountAlong = visit.OrdinalCountAlong, JunctionOrdinal = visit.JunctionOrdinal,
            PhysicalOccurrence = visit.Maneuver.PlanningVisitOrdinal is {} ordinal ? (visit.Maneuver.Id,ordinal) : null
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
