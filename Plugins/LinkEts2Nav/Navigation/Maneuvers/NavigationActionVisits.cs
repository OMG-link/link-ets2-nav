using System.Globalization;

namespace LinkEts2Nav.Core.Guidance;

/// <summary>One occurrence mapped onto stable route metres.</summary>
internal sealed class NavigationActionVisit(NavigationManeuver maneuver, string id, double along,double discoveredAlong)
{
    public NavigationManeuver Maneuver = maneuver;
    public readonly string Id = id;
    public double Along = along;
    public readonly double DiscoveredAlong = discoveredAlong;
    public double? EntryAlong;
    public double? EndAlong;
    public LaneActionInterval? Approach;
    public double? SequenceStartAlong;
    public long? SdkRouteGeneration;
    public SpeechSequence? DenseSummary;
    public double? BriefingAlong;
    public bool BriefingStrict;
    public NavigationBriefingReason BriefingReason;
    public string? PredecessorId;
    public double? OrdinalCountAlong;
    public int? JunctionOrdinal;
    public int Generation;
    public bool BoundaryOnly;
    internal bool Finalized;
    internal NavigationManeuver Wording => Maneuver with{DistanceMeters=0,EndDistanceMeters=null,EntryDistanceMeters=null,
        EntryId="",ExitId="",ApproachInterval=null,SpeechSequenceStartDistanceMeters=null};
}

/// <summary>Reconciles structural observations with previously identified route visits.</summary>
internal sealed class NavigationActionVisits
{
    private readonly Dictionary<string,NavigationActionVisit> actions = new(StringComparer.Ordinal);
    private string? frame;

    internal void RefreshDestination(Func<PlaceSpeechValue, bool>? canSpeak)
    {
        foreach (var visit in actions.Values)
            visit.Maneuver = PlaceNameSpeech.SelectDestination(visit.Maneuver, canSpeak);
    }

    public void Reset(string? coordinateFrame)
    {
        actions.Clear();
        frame = coordinateFrame;
    }

    public NavigationActionVisit[] Align(double playerAlong, IReadOnlyList<NavigationManeuver> maneuvers,
        bool replaceRoute, long? sdkRouteGeneration, string source, SpeechTriggerScheduler scheduler,
        HashSet<string> replacedSequences, IReadOnlyList<NavigationManeuver> passageConstraints,
        bool continuing=false)
    {
        // Use the physical entrance to anchor the same visit as the stable navigation route
        // advances or the maneuver's exit changes within the same route generation.
        // Separate visits have distinct entrance positions.
        if(sdkRouteGeneration is {} routeVersion)
            foreach(var previous in actions.Where(p=>p.Value.SdkRouteGeneration is {} old && old!=routeVersion).ToArray())
            {
                replacedSequences.Add(SequenceId(previous.Value));actions.Remove(previous.Key);
            }
        var constraintIds = passageConstraints.Select(action => action.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in actions.Where(pair => pair.Value.BoundaryOnly && !constraintIds.Contains(pair.Value.Maneuver.Id))
            .Select(pair => pair.Key).ToArray())
            actions.Remove(key);
        var inputs=new List<(NavigationManeuver Maneuver,string Key,double? Start,long? Generation)>();
        foreach(var m in maneuvers.Concat(passageConstraints))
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
                // Match existing occurrences by their nearest aligned route position.
                // Reserve each occurrence for at most one incoming visit in this batch.
                var used=inputs.Select(p=>p.Key).ToHashSet(StringComparer.Ordinal);
                var existing=actions.Where(p=>p.Value.Maneuver.Id==m.Id&&!used.Contains(p.Key)
                    &&(m.PlanningVisitOrdinal is {} ordinal?p.Value.Maneuver.PlanningVisitOrdinal==ordinal
                        :!continuing||Math.Abs(p.Value.Along-(playerAlong+m.DistanceMeters))<=.001))
                    .OrderBy(p=>Math.Abs(p.Value.Along-(playerAlong+m.DistanceMeters))).FirstOrDefault();
                if(existing.Value is not null)key=existing.Key;
                else if(used.Contains(key)||m.PlanningVisitOrdinal.HasValue&&actions.ContainsKey(key))
                    key+=":occurrence:"+(m.PlanningVisitOrdinal?.ToString(CultureInfo.InvariantCulture)
                        ??inputs.Count(p=>p.Maneuver.Id==m.Id).ToString(CultureInfo.InvariantCulture));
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
            if(continuing&&state.Finalized)continue;
            state.Maneuver=m;
            state.BoundaryOnly=constraintIds.Contains(m.Id);
            state.SequenceStartAlong=start;
            // Rebuilds can refine geometry or the route coordinate mapping.
            // Keep occurrence IDs and the consumed ledger, not stale coordinates.
            state.Along=playerAlong+m.DistanceMeters;
            state.EntryAlong=playerAlong+m.EntryDistanceMeters;
            state.Approach=m.ApproachInterval is {} interval
                ? new(playerAlong+interval.StartMeters,playerAlong+interval.EndMeters) : null;
            if(m.EndDistanceMeters is {} end)
            {
                if(start is null)state.EndAlong = playerAlong+end;
                else foreach(var member in actions.Values.Where(p=>p.Maneuver.SpeechSequenceId==m.SpeechSequenceId
                    && (sdkVisit.HasValue?p.SdkRouteGeneration==sdkVisit:p.SequenceStartAlong==start)&&(!continuing||!p.Finalized)))
                    member.EndAlong=playerAlong+end;
            }
        }
        var confirmedThrough=inputs.Where(input=>input.Maneuver.IsMainRoadContinuation)
            .Select(input=>actions[input.Key]).ToLookup(visit=>visit.Maneuver.EntryId);
        foreach(var prior in actions.Values.Where(visit=>visit.Maneuver.Kind==ManeuverKind.ChooseLanes&&(!continuing||!visit.Finalized)))
        {
            var old=prior.Maneuver;
            if(confirmedThrough[old.EntryId].Any(through=>through.Maneuver.ExitId==old.ExitId
                && through.Maneuver.JunctionId==old.JunctionId && through.EntryAlong is {} entry
                && prior.EntryAlong is {} oldEntry && through.EndAlong is {} end && prior.EndAlong is {} oldEnd
                && oldEntry<end && entry<oldEnd))
            {
                // Refined geometry can identify through travel under a different action ID.
                // Keep the old series' exit for any audio that already entered playback.
                prior.Maneuver=old with{IsMainRoadContinuation=true,AnnouncementMode=NavigationAnnouncementMode.Silent};
            }
        }
        return actions.Values.OrderBy(p=>p.Along).ThenBy(p=>p.Maneuver.SpeechSequenceOrder).ToArray();
    }

    internal void Discard(IReadOnlySet<string> unconfirmed)
    {
        foreach(var key in actions.Where(pair=>unconfirmed.Contains(pair.Value.Id)&&!pair.Value.Finalized)
            .Select(pair=>pair.Key).ToArray())actions.Remove(key);
    }

    private static string VisitSuffix(double? start,long? sdkGeneration)=>sdkGeneration is {} generation
        ?":route:"+generation.ToString(CultureInfo.InvariantCulture):start is {} value?":visit:"+value.ToString("R",CultureInfo.InvariantCulture):"";
    internal string FrameSuffix()=>frame is null?"":"#"+frame;
    internal string SequenceId(NavigationActionVisit state)=>state.Maneuver.SpeechSequenceId is not {} shared?state.Id
        :shared+(state.SequenceStartAlong is {} visit?VisitSuffix(visit,state.SdkRouteGeneration):"@"+state.Generation)+FrameSuffix();
}
