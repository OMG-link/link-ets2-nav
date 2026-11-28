using System.Globalization;

namespace LinkEts2Nav.Core.Guidance;

/// <summary>Places speech on the route when actions are discovered, never when they become current.</summary>
public sealed class NavigationEventPlanner(string source = "navigation")
{
    private static readonly int[] Stages = [NavigationPrompts.MaximumPreviewDistanceMeters,500,200,100];
    private const int JunctionLaneDistance=200;
    private sealed class ActionPlan(NavigationManeuver maneuver, string id, double along,double discoveredAlong)
    {
        public NavigationManeuver Maneuver = maneuver;
        public readonly string Id = id;
        public double Along = along;
        public readonly double DiscoveredAlong = discoveredAlong;
        public double? EndAlong;
        public double? SequenceStartAlong;
        public long? SdkRouteGeneration;
        public SpeechSequence? DenseSummary;
        public double? BriefingAlong;
        public bool BriefingStrict;
        public int Generation;
    }
    private readonly Dictionary<string,ActionPlan> actions = new(StringComparer.Ordinal);
    private readonly EnvironmentPreviewPlanner environment=new();
    private string? session, frame;
    private double? origin;
    public void Reset(){actions.Clear();environment.Reset();session=frame=null;origin=null;}

    public GuidanceSourcePlan Build(string sessionId,string routeRevision,DateTimeOffset observedAt,
        double playerAlong,IReadOnlyList<NavigationManeuver> maneuvers,bool active,bool deferred,
        bool confirmedContinuation,SpeechTriggerScheduler scheduler,string? coordinateFrame=null,
        double? initialBoundaryAlong=null,bool replaceRoute=false,double? confirmedContinuationEndAlong=null,long? sdkRouteGeneration=null)
    {
        if(session!=sessionId||frame!=coordinateFrame){Reset();session=sessionId;frame=coordinateFrame;}
        origin ??= playerAlong;
        // The retained physical entrance anchors one visit even after the SDK
        // truncates its route prefix or selects a different exit. Distinct later
        // visits have distinct entrance positions, without another lifecycle cache.
        var replacedSequences=new HashSet<string>(StringComparer.Ordinal);
        if(sdkRouteGeneration is {} routeVersion)
            foreach(var previous in actions.Where(p=>p.Value.SdkRouteGeneration is {} old && old!=routeVersion).ToArray())
            {
                replacedSequences.Add(SequenceId(previous.Value));actions.Remove(previous.Key);
            }
        var inputs=new List<(NavigationManeuver Maneuver,string Key,double? Start,long? Generation)>();
        foreach(var m in maneuvers)
        {
            long? sdkVisit=m.HasSdkVisitIdentity?sdkRouteGeneration:null;
            double? start=null;
            if(m.SpeechSequenceId is not null&&m.SpeechSequenceStartDistanceMeters is {} relative)
            {
                double candidate=playerAlong+relative;
                start=sdkVisit.HasValue?candidate:actions.Values.Where(p=>p.Maneuver.SpeechSequenceId==m.SpeechSequenceId)
                    .Select(p=>p.SequenceStartAlong).Concat(inputs.Where(p=>p.Maneuver.SpeechSequenceId==m.SpeechSequenceId).Select(p=>p.Start))
                    .FirstOrDefault(p=>p is {} v&&Math.Abs(v-candidate)<=.0001)??candidate;
            }
            string key=m.Id+VisitSuffix(start,sdkVisit);
            // A geometric refinement also carries earlier physical actions. Update the
            // ones already planned without introducing a newly discovered cue behind the truck.
            if(sdkVisit.HasValue && m.DistanceMeters<0 && !actions.ContainsKey(key))continue;
            if(start is null)
            {
                // One route can visit the same physical entrance/exit repeatedly.
                // Match existing occurrences by their nearest route position when
                // a prefix is trimmed; never overwrite another visit in this batch.
                var used=inputs.Select(p=>p.Key).ToHashSet(StringComparer.Ordinal);
                var existing=actions.Where(p=>p.Value.Maneuver.Id==m.Id&&!used.Contains(p.Key))
                    .OrderBy(p=>Math.Abs(p.Value.Along-(playerAlong+m.DistanceMeters))).FirstOrDefault();
                if(existing.Value is not null)key=existing.Key;
                else if(used.Contains(key))key+=":occurrence:"+inputs.Count(p=>p.Maneuver.Id==m.Id);
            }
            inputs.Add((m,key,start,sdkVisit));
        }
        var incoming=inputs.Select(p=>p.Key).ToHashSet(StringComparer.Ordinal);
        if(replaceRoute)
            foreach(var key in actions.Where(p=>p.Value.Along>playerAlong&&!incoming.Contains(p.Key)).Select(p=>p.Key).ToArray())
                actions.Remove(key);
        foreach(var (m,key,start,sdkVisit) in inputs)
        {
            if(!actions.TryGetValue(key,out var state))
                actions[key]=state=new(m,key+"@0"+FrameSuffix(),playerAlong+m.DistanceMeters,playerAlong){SdkRouteGeneration=sdkVisit};
            else if(start is null&&scheduler.IsConsumed(source,SpeechSequence.EndTriggerId(state.Id))
                &&state.EndAlong is {} oldEnd&&playerAlong+m.DistanceMeters>oldEnd)
            {
                int generation=state.Generation+1;
                actions[key]=state=new(m,key+"@"+generation+FrameSuffix(),playerAlong+m.DistanceMeters,playerAlong){Generation=generation};
            }
            state.Maneuver=m;
            state.SequenceStartAlong=start;
            // Rebuilds can refine geometry or the route coordinate mapping.
            // Keep occurrence IDs and the consumed ledger, not stale coordinates.
            state.Along=playerAlong+m.DistanceMeters;
            if(m.EndDistanceMeters is {} end)
            {
                if(start is null)state.EndAlong = playerAlong+end;
                else foreach(var member in actions.Values.Where(p=>p.Maneuver.SpeechSequenceId==m.SpeechSequenceId
                    && (sdkVisit.HasValue?p.SdkRouteGeneration==sdkVisit:p.SequenceStartAlong==start)))
                    member.EndAlong=playerAlong+end;
            }
        }
        var ordered=actions.Values.OrderBy(p=>p.Along).ThenBy(p=>p.Maneuver.SpeechSequenceOrder).ToArray();
        var sites=ordered.Select(p=>new JunctionSpeechSite(p.Id,p.Maneuver.JunctionId??p.Id,p.Along,p.EndAlong,p.DiscoveredAlong,
            p.Maneuver.Kind==ManeuverKind.Straight,p.Maneuver.IsMinorStraight&&p.Maneuver.JunctionKind==NavigationJunctionKind.Ordinary,
            IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly,p.Maneuver.StraightExitSides)).ToArray();
        var counted=new HashSet<string>(StringComparer.Ordinal);
        // Retained action plans also retain the meaning of their earlier fixed
        // count point after its series ends. No extra "already counted" cache.
        foreach(var p in ordered.Where(p=>UsesPassageHelpers(p.Maneuver)&&p.BriefingAlong is not null))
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
            string sequence=SequenceId(state);
            if(scheduler.IsConsumed(source,SpeechSequence.EndTriggerId(sequence)))continue;
            if(m.AnnouncementMode==NavigationAnnouncementMode.DistancePreview)
            {
                environmentEvents.Add(new(state.Id,"lane-reduction",state.Along,state.EndAlong,
                    meters=>meters>0?NavigationPrompts.AtDistance(m.Kind,meters,0,m.Instruction):NavigationPrompts.Execute(m.Kind,m.Instruction)));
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
            ActionPlan? predecessor=ordered.Take(i).LastOrDefault(p=>IsNavigationAction(p.Maneuver)&&!p.Maneuver.ExecutionOnly
                &&(!m.ExecutionOnly||m.JunctionId is null||p.Maneuver.JunctionId!=m.JunctionId));
            // A newly known decision takes ownership of the same physical stretch.
            // Keep its normal distance/execution series; withdraw the old unknown
            // wording rather than letting map-window retention resurrect it.
            if(!m.ExecutionOnly&&IsNavigationAction(m)&&state.EndAlong is not null)
                replacedSequences.Add(ContinuationId(predecessor));
            if(state.BriefingAlong is not null&&predecessor?.EndAlong is {} refinedEnd)
            {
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
                    state.BriefingAlong=Math.Max(playerAlong,boundary??playerAlong);
                    state.BriefingStrict=boundary is {} end&&state.BriefingAlong==end;
                }
                else if(predecessor.EndAlong is {} end)
                {
                    state.BriefingAlong=Math.Max(playerAlong,end);state.BriefingStrict=state.BriefingAlong==end;
                }
            }
            if(m.JunctionLaneInstruction is not null&&state.BriefingAlong is {} briefing
                &&state.Along-briefing>JunctionLaneDistance&&(m.Kind==ManeuverKind.ChooseLanes
                    ||DistancePreviewStages.FirstStage(state.Along-briefing,Stages)==JunctionLaneDistance))
            {
                // If the first briefing already belongs to the 200 m stage, give
                // direction and lanes together at that point.
                state.BriefingAlong=state.Along-JunctionLaneDistance;state.BriefingStrict=false;
            }
            double? initial=state.BriefingAlong is {} anchor?Math.Max(0,state.Along-anchor):null;
            int? firstStage=initial is {} initialDistance?DistancePreviewStages.FirstStage(initialDistance,Stages):null;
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
            string overviewId=state.Id+":overview";
            if(!m.ExecutionOnly&&initial is >=50)
            {
                int rounded=(int)NavigationPrompts.RoundDistance(initial.Value);
                string text=initial>Stages[0]?NavigationPrompts.Continue(initial.Value)
                    :NavigationPrompts.AtDistance(m.Kind,rounded,firstStage==countStage?ordinal:0,Instruction(m,firstStage??rounded));
                triggers.Add(new(overviewId,state.Id,SpeechTriggerKind.Overview,state.BriefingAlong!.Value,text)
                    {Enabled=active,StrictCrossing=state.BriefingStrict,SequenceOrder=-initial.Value,Silent=silent,SkipAtSpeedKph=firstStage==100?60:null});
            }
            foreach(int stage in Stages)
            {
                if(m.ExecutionOnly||initial is null||!DistancePreviewStages.Includes(initial.Value,stage,Stages))continue;
                string text=NavigationPrompts.AtDistance(m.Kind,stage,stage==countStage?ordinal:0,Instruction(m,stage));
                triggers.Add(new(state.Id+":"+stage,state.Id,SpeechTriggerKind.Advance,state.Along-stage,text)
                    {Enabled=active,Silent=silent,SequenceOrder=-stage,SkipAtSpeedKph=stage==100?60:null});
            }
            if(state.BriefingAlong is {} start)
            {
                double executionAlong=Math.Max(state.Along-20,start);
                bool strict=executionAlong==start&&state.BriefingStrict;
                // A preceding action can leave no part of this action's interval
                // available. Its normal end still closes the series; do not cue it late.
                if(state.EndAlong is {} finish&&(executionAlong>finish||executionAlong==finish&&strict))continue;
                triggers.Add(new(state.Id+":execute",state.Id,SpeechTriggerKind.Execution,executionAlong,NavigationPrompts.Execute(m.Kind,m.ExecutionInstruction??Instruction(m,0)))
                    {Enabled=active,StrictCrossing=strict,Silent=silent,Priority=0,SequenceOrder=m.ExecutionOnly?m.SpeechSequenceOrder:0,
                        Window=new(start,ExecutionDue,state.BriefingStrict)});
            }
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
                events.Add(new(id,start,"沿当前道路行驶"));
                triggers.Add(new(id+":overview",id,SpeechTriggerKind.Overview,start,NavigationPrompts.Continue()){Enabled=active});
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
                auxiliaries.Add(new(id,oldSummary.End,[new(id,state.Along,"密集直行提示已被动作计数替代")],[],ended:true));
                state.DenseSummary=null;
            }
        }
        auxiliaries.AddRange(dense);
        if(replaceRoute)environment.Reconcile(environmentEvents.Select(e=>e.Id).ToHashSet(StringComparer.Ordinal),playerAlong,scheduler,source);
        var environmental=environment.Build(source,playerAlong,environmentEvents,scheduler,active);
        var complete=events.GroupBy(e=>e.SequenceId).Where(g=>sequences.TryGetValue(g.Key,out var end)&&end.End is not null)
            .Select(g=>new SpeechSequence(g.Key,new RouteSpeechEnd(sequences[g.Key].End!.Value),g.ToArray(),
                triggers.Where(t=>g.Any(e=>e.Id==t.EventId)).ToArray(),sequences[g.Key].Ended)).ToArray();
        // Later actions now have their actual first-speaking boundary. Compose
        // executions only after that shared planning step, rather than predicting it.
        var executionTexts=ordered.Select((p,i)=>(p.Id,Text:Execution(ordered,i,playerAlong))).ToDictionary(p=>p.Id,p=>p.Text);
        complete=complete.Select(s=>s.MapTriggers(t=>t.Kind==SpeechTriggerKind.Execution
            ?t with{Text=executionTexts[t.EventId]}:t)).ToArray();
        complete=JoinPassages(ordered,complete,auxiliaries);
        return new(source,sessionId,routeRevision,playerAlong,active,observedAt,[..complete,..auxiliaries,..environmental.Sequences])
            {PrepareWhileInactive=active,CoordinateFrame=coordinateFrame,ReplacedSequenceIds=replacedSequences.ToArray()};
    }
    // Keep physical series independent. Playback confirms the optional second
    // clause before retiring its own trigger; queueing the first clause is not enough.
    private static SpeechSequence[] JoinPassages(IReadOnlyList<ActionPlan> ordered,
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
            double nextAction=ordered.Where(p=>p.Along>state.Along&&IsNavigationAction(p.Maneuver))
                .Select(p=>p.Along).DefaultIfEmpty(double.PositiveInfinity).Min();
            var following=passages.FirstOrDefault(p=>p.Event.AlongMeters>state.Along
                &&p.Event.AlongMeters<nextAction&&p.Event.AlongMeters-state.Along<100);
            if(following.Event is null)return t;
            string alone=NavigationPrompts.Execute(state.Maneuver.Kind,state.Maneuver.ExecutionInstruction??Instruction(state.Maneuver,0));
            return t with{Text=NavigationPrompts.Then(alone,ManeuverKind.Straight,
                following.Event.AlongMeters-state.Along,following.Trigger.Text.TrimEnd('\u3002')),
                FollowOn=new(following.Event.Id,following.Sequence.Id,following.Trigger.Id,alone)};
        })).ToArray();
    }

    /// <summary>Ordinary decisions share one chain; environment and proven main-road continuations do not block it.</summary>
    public static bool IsNavigationAction(NavigationManeuver m)=>m.Kind!=ManeuverKind.Straight&&m.AnnouncementMode==NavigationAnnouncementMode.Normal&&!m.IsMainRoadContinuation;
    // Actual junction passages remain useful before non-junction destinations;
    // only a driving decision can itself be numbered as the target junction.
    private static bool UsesPassageHelpers(NavigationManeuver m)=>IsNavigationAction(m)&&!m.ExecutionOnly;
    private static bool UsesJunctionOrdinal(NavigationManeuver m)=>UsesPassageHelpers(m)&&m.UseJunctionOrdinal&&NavigationPrompts.CanUseJunctionOrdinal(m.Kind);
    private static string VisitSuffix(double? start,long? sdkGeneration)=>sdkGeneration is {} generation
        ?":route:"+generation.ToString(CultureInfo.InvariantCulture):start is {} value?":visit:"+value.ToString("R",CultureInfo.InvariantCulture):"";
    private string FrameSuffix()=>frame is null?"":"#"+frame;
    private string SequenceId(ActionPlan state)=>state.Maneuver.SpeechSequenceId is not {} shared?state.Id
        :shared+(state.SequenceStartAlong is {} visit?VisitSuffix(visit,state.SdkRouteGeneration):"@"+state.Generation)+FrameSuffix();
    private string ContinuationId(ActionPlan? previous)=>"continuation:"+(previous is null?"origin"+FrameSuffix():SequenceId(previous));
    private static string? Instruction(NavigationManeuver m,int stage)=>stage<=JunctionLaneDistance&&m.JunctionLaneInstruction is {} lanes
        ?lanes:stage is 0 or 100?m.NearInstruction??m.Instruction:m.Instruction;
    private static int ActionIndex(IReadOnlyList<ActionPlan> list,int start)
    {for(int i=start;i<list.Count;i++)if(IsNavigationAction(list[i].Maneuver))return i;return -1;}
    private static bool ExecutionDue(SpeechTriggerContext context)
        =>context.DistanceToEventMeters<=Math.Max(0,context.SpeedMetersPerSecond)*2;

    private static string Execution(IReadOnlyList<ActionPlan> list,int i,double playerAlong)
    {
        var m=list[i].Maneuver;string text=NavigationPrompts.Execute(m.Kind,m.ExecutionInstruction??Instruction(m,0));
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
            if(list[next].Along-playerAlong<=JunctionLaneDistance)nextInstruction=lanes;
            else if(list[next].Maneuver.Kind==ManeuverKind.ChooseLanes)return text;
        }
        return NavigationPrompts.Then(text,list[next].Maneuver.Kind,spokenDistance,nextInstruction);
    }
}
