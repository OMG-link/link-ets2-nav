namespace LinkEts2Nav.Core.Guidance;

/// <summary>One event/trigger table shared by producers. Updated only by the serialized game loop.</summary>
public sealed class GuidanceTimeline
{
    private readonly Dictionary<string,GuidanceSourcePlan> sources=new(StringComparer.Ordinal);
    private string? session;
    public IReadOnlyList<GuidanceSourcePlan> Sources=>sources.Values.OrderBy(p=>p.Source,StringComparer.Ordinal).ToArray();

    public void Publish(GuidanceSourcePlan plan)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plan.Source);
        if(session!=plan.SessionId){sources.Clear();session=plan.SessionId;}
        if(!double.IsFinite(plan.PlayerAlongMeters))throw new ArgumentException("Invalid route progress.",nameof(plan));
        if(plan.Sequences.Select(s=>s.Id).Distinct(StringComparer.Ordinal).Count()!=plan.Sequences.Count
            ||plan.Events.Select(e=>e.Id).Distinct(StringComparer.Ordinal).Count()!=plan.Events.Count
            ||plan.Triggers.Select(t=>t.Id).Distinct(StringComparer.Ordinal).Count()!=plan.Triggers.Count)
            throw new ArgumentException("Duplicate published series, event or point.",nameof(plan));
        var replaced=plan.ReplacedSequenceIds.ToHashSet(StringComparer.Ordinal);
        if(replaced.Any(string.IsNullOrWhiteSpace)||plan.Sequences.Any(s=>replaced.Contains(s.Id)))
            throw new ArgumentException("A replacement must name a different, valid series.",nameof(plan));
        // A complete series survives a moving map window through its end; no
        // separate queue tombstones or loose event/point reconciliation are needed.
        if(plan.CoordinateFrame is not null&&sources.TryGetValue(plan.Source,out var previous)
            &&previous.CoordinateFrame==plan.CoordinateFrame&&plan.PlayerAlongMeters>=previous.PlayerAlongMeters)
        {
            if(plan.PreservesFinalizedNavigation)
            {
                var observedEnds=previous.Sequences.Where(sequence=>sequence.Ended).ToDictionary(sequence=>sequence.Id);
                if(observedEnds.Count>0)
                    plan=plan with{Sequences=plan.Sequences.Select(sequence=>observedEnds.GetValueOrDefault(sequence.Id)??sequence).ToArray()};
            }
            var current=plan.Sequences.Select(s=>s.Id).ToHashSet(StringComparer.Ordinal);
            var deferred=plan.DeferredEventIds.ToHashSet(StringComparer.Ordinal);
            var unplanned=plan.UnplannedActionIds.ToHashSet(StringComparer.Ordinal);
            var retained=previous.Sequences.Where(s=>!current.Contains(s.Id)&&!replaced.Contains(s.Id)
                &&!s.Events.Any(e=>deferred.Contains(e.Id)||unplanned.Contains(e.Id))
                &&!unplanned.Any(id=>s.Id.StartsWith(id+":through:",StringComparison.Ordinal)||s.Id=="straight-chain:"+id)
                &&(s.EndAlongMeters is null||s.EndAlongMeters>=previous.PlayerAlongMeters)
                &&(plan.ConfirmedRouteEndAlong is not {} end
                    || (s.EndAlongMeters??s.Events.Max(e=>e.AlongMeters))<=end+.0001));
            plan=plan with{Sequences=[..plan.Sequences,..retained]};
        }
        sources[plan.Source]=plan;
    }

    public void Suspend(string source)
    {
        if(sources.TryGetValue(source,out var plan))sources[source]=plan with{Active=false,PrepareWhileInactive=false};
    }
    /// <summary>Position ticks refresh progress and freshness without publishing or merging any event structure.</summary>
    public void UpdateProgress(string source,string sessionId,double along,DateTimeOffset observedAt,bool active)
    {
        if(!double.IsFinite(along))throw new ArgumentException("Invalid route progress.",nameof(along));
        if(sources.TryGetValue(source,out var plan)&&plan.SessionId==sessionId)
            sources[source]=plan with{PlayerAlongMeters=along,ObservedAt=observedAt,Active=active,PrepareWhileInactive=active};
    }
    /// <summary>A known physical boundary was passed even though road projection is no longer available.</summary>
    public void ObservePassage(string source,string eventPrefix,DateTimeOffset observedAt)
    {
        if(!sources.TryGetValue(source,out var plan))return;
        var nearest=plan.Sequences.Where(s=>!s.Ended&&s.Events.Any(e=>e.Id.StartsWith(eventPrefix,StringComparison.Ordinal)))
            .OrderBy(s=>s.EndAlongMeters<plan.PlayerAlongMeters?double.PositiveInfinity:s.EndAlongMeters).FirstOrDefault();
        var ended=nearest is null?new HashSet<SpeechSequence>():[nearest];
        if(ended.Count==0)return;
        sources[source]=plan with{ObservedAt=observedAt,Sequences=plan.Sequences.Select(s=>ended.Contains(s)
            ?new SpeechSequence(s.Id,s.End,s.Events,[],ended:true):s).ToArray()};
    }
    public void Clear(string source)=>sources.Remove(source);
    internal void ResumeAfterFerry(string nextSession)
    {
        session = nextSession;
        foreach (var source in sources.Keys.ToArray())
            sources[source] = sources[source] with {SessionId=nextSession,Active=false,PrepareWhileInactive=false};
    }

    public void Reset(){sources.Clear();session=null;}
}
