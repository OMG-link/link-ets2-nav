using LinkEts2Nav.Map;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
namespace LinkEts2Nav.Runtime;

public sealed record GuidancePointDiagnostic(string EventId,string TriggerId,string Text,double RemainingMeters,bool Enabled)
{
    public double? WindowStartRemainingMeters {get;init;}
    public int? DistanceStageMeters { get; init; }
}
public sealed record GuidanceSequenceEndDiagnostic(string Source,string SequenceId,double? RemainingMeters,bool ObservedPassage);
public sealed record GuidanceActionDiagnostic(string Source, string? CoordinateFrame, double PlayerAlong, NavigationActionPlanning Action);
public sealed record GuidanceDiagnostic(int EventCount,int TriggerCount,
    IReadOnlyList<QueuedGuidanceSpeech> Pending,IReadOnlyList<GuidanceTriggerResult> LatestTriggers,string? LastPlayed)
{
    public IReadOnlyList<GuidanceActionDiagnostic> Actions { get; init; } = [];
    public IReadOnlyList<GuidancePlaybackReceipt> Playback { get; init; } = [];
    public IReadOnlyList<GuidancePointDiagnostic> Upcoming {get;init;}=[];
    public IReadOnlyList<GuidanceSequenceEndDiagnostic> SequenceEnds {get;init;}=[];
}

/// <summary>Single bridge between the event table, trigger scheduler, synthesis cache and playback owner.</summary>
public sealed class GuidanceCoordinator
{
    private readonly SpeechPreparationCache? cache;
    private readonly GuidancePlaybackManager? playback;
    private readonly Action<string> log;
    private Func<SpeechTrigger,bool>? AnalysisAudioReady { get; init; }
    private readonly object gate=new();
    private readonly EnvironmentPreviewPlanner environment=new();
    private readonly NavigationJourneyTracker journey=new();
    private NavigationJourneyNotice? pendingJourney;
    private DateTimeOffset nextJourneyEstimate;
    private string? journeyEstimateFailure;
    /// <summary>Host-owned metadata can become ready before nearby map sectors. Null means not prepared yet.</summary>
    public Func<NavigationRouteState,RouteJourneyEstimate?>? JourneyEstimateProvider {get;set;}

    private string? environmentFrame;
    private long? activeRouteContinuity;
    private string? weakSignalId;
    private DateTimeOffset? journeyEndedAt;
    private string? session,lastPlayed;
    private readonly Dictionary<string,string> playedBySource=new(StringComparer.Ordinal);
    private IReadOnlyList<GuidanceTriggerResult> latest=[];
    private readonly NavigationRouteCursor routes = new();
    internal NavigationRouteState CurrentRoute => routes.Current;
    internal long RoutePlanVersion { get; private set; }
    private bool suppressReplanNotice;
    private readonly Dictionary<string,string> lastQueued=new(StringComparer.Ordinal);
    private readonly HashSet<(string Source,string Id)> notifications=[];
    private const string SignalSource="position-signal";
    private static readonly SpeechUtterance WeakSignal = SpeechTemplates.WeakSignal.Instance.Create();
    public GuidanceTimeline Timeline { get; }=new();
    public SpeechTriggerScheduler Scheduler { get; }=new();
    public event Action<QueuedGuidanceSpeech>? Queued;
    internal IReadOnlyList<GuidanceTriggerResult> LatestTriggers => latest;
    internal static GuidanceCoordinator ForAnalysis(SpeechPreparationCache? cache) =>
        new(cache) { AnalysisAudioReady = cache is null ? null : trigger =>
            cache.GetResult(new(trigger.Text,trigger.Content)).Audio is not null };
    public GuidanceCoordinator(SpeechPreparationCache? cache=null,GuidancePlaybackManager? playback=null,Action<string>? log=null)
    {
        this.cache=cache;this.playback=playback;this.log=log??(_=>{});
        if(playback is not null)playback.PlaybackCompleted+= (speech, receipt) =>
        {
            lock(gate)
            {
                if(!playback.IsCurrent(receipt))return;
                lastPlayed=receipt.SpokenText??speech.Text;
                playedBySource[speech.Source]=lastPlayed;
            }
        };
    }
    public string? LastPlayed(string source){lock(gate)return playedBySource.GetValueOrDefault(source);}
    public string? LastQueued(string source)=>lastQueued.GetValueOrDefault(source);
    public GuidanceDiagnostic Diagnostic
    {get{lock(gate)return new(Timeline.Sources.Sum(p=>p.Events.Count),Timeline.Sources.Sum(p=>p.Triggers.Count),playback?.Pending??[],latest,lastPlayed)
        {
        Playback=playback?.RecentPlayback??[],
        Actions=Timeline.Sources.SelectMany(p=>p.ActionPlanning.Select(action=>new GuidanceActionDiagnostic(p.Source,p.CoordinateFrame,p.PlayerAlongMeters,action)))
            .OrderBy(item=>Math.Abs(item.Action.ActionAlong-item.PlayerAlong)).Take(64).ToArray(),
        Upcoming=Timeline.Sources.SelectMany(p=>p.Triggers
        .Where(t=>!Scheduler.IsConsumed(p.Source,t.Id)&&!t.Silent)
        .Select(t=>new GuidancePointDiagnostic(t.EventId,t.Id,t.Text,t.AlongMeters-p.PlayerAlongMeters,t.Enabled)
            {WindowStartRemainingMeters=t.Window?.StartAlongMeters-p.PlayerAlongMeters,DistanceStageMeters=t.DistanceStageMeters}))
        .OrderBy(p=>p.RemainingMeters).Take(64).ToArray(),SequenceEnds=Timeline.Sources.SelectMany(p=>p.Sequences
            .Select(s=>new GuidanceSequenceEndDiagnostic(p.Source,s.Id,s.EndAlongMeters-p.PlayerAlongMeters,s.Ended))).ToArray()};}}
    internal NavigationRouteState RouteFor(GameDataSnapshot data)
    {
        EnsureSession(data.SessionId);
        var route = routes.Observe(data);
        if (route.CurrentNode is not null)
        {
            if (activeRouteContinuity is { } previous && previous != route.ContinuityGeneration)
            {
                suppressReplanNotice = ResetSpeechPlans(replanning: true);
                pendingJourney = null;
                nextJourneyEstimate = default;
                journeyEstimateFailure = null;
                RoutePlanVersion++;
            }
            activeRouteContinuity = route.ContinuityGeneration;
            journeyEndedAt = null;
        }
        return route;
    }
    public void Notify(string source,string sessionId,GuidanceNotification notification)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Text);
        EnsureSession(sessionId);
        if(!notifications.Add((source,notification.Id)))return;
        lastQueued[source]=notification.Text;
        string id="notification:"+notification.Id;
        log("Immediate speech queued: "+notification.Text+" event="+id);
        playback?.Notify(source,notification);
        Queued?.Invoke(new(source,id,id,0,notification.Priority,notification.Text)
            {IsNotification=true,Content=notification.Content});
    }
    public void PrepareNotifications(string source,IReadOnlyList<string> texts)
        =>cache?.UpdatePlan("notification-preparation:"+source,texts,5);
    public bool IsPrepared(string text)=>cache?.IsReady(text)==true;
    internal void PrepareNotification(string source, SpeechUtterance cue)
        => cache?.UpdateRequests("notification-preparation:" + source, [new(cue.Text, cue, false, 5, null, 0)]);
    public void Publish(GuidanceSourcePlan plan)
    {
        EnsureSession(plan.SessionId);
        if(journeyEndedAt==plan.ObservedAt)return;
        playback?.BeginUpdate();
        var previous=Timeline.Sources.FirstOrDefault(p=>p.Source==plan.Source);
        Timeline.Publish(plan);
        if(cache is not null&&previous is not null)
        {
            var published=Timeline.Sources.Single(source=>source.Source==plan.Source);
            var available=published.Active||published.PrepareWhileInactive
                ?published.Triggers.Where(trigger=>!trigger.Silent).ToDictionary(trigger=>trigger.Id,StringComparer.Ordinal)
                :new Dictionary<string,SpeechTrigger>(StringComparer.Ordinal);
            var invalidated=previous.Triggers.Where(trigger=>!available.TryGetValue(trigger.Id,out var replacement)
                    ||trigger.Text!=replacement.Text||trigger.Content!=replacement.Content)
                .Select(trigger=>PreparationId(plan.Source,trigger.Id)).ToHashSet(StringComparer.Ordinal);
            if(invalidated.Count>0)cache.InvalidateRequests(PreparationChannel,invalidated);
        }
        if(previous is not null&&plan.ReplacedSequenceIds.Count>0)
        {
            var replaced=plan.ReplacedSequenceIds.ToHashSet(StringComparer.Ordinal);
            playback?.Withdraw(plan.Source,previous.Sequences.Where(s=>replaced.Contains(s.Id)).SelectMany(s=>s.Events).Select(e=>e.Id));
        }
        playback?.Refresh(plan.Source,plan.Triggers);
    }
    public void PublishLandmarks(WarningSnapshot snapshot,IReadOnlyList<PlannedCameraWarning> plans,
        IReadOnlyList<CameraPassage>? passages=null,double? cameraPlayerAlong=null,string? cameraFrame=null,
        IReadOnlyList<CameraObservation>? observations=null, bool fixedReference = false)
    {
        EnsureSession(snapshot.SessionId);
        var route=Timeline.Sources.FirstOrDefault(p=>p.Source=="navigation"&&p.Active
            &&p.ObservedAt==snapshot.ObservedAt&&p.CoordinateFrame is not null);
        double playerAlong = fixedReference ? cameraPlayerAlong ?? 0 : route?.PlayerAlongMeters ?? cameraPlayerAlong ?? 0;
        string? frame = fixedReference ? cameraFrame : route?.CoordinateFrame ?? cameraFrame;
        var input=new List<EnvironmentPreviewEvent>();
        var kinds=new Dictionary<string,WarningDistanceKind>();
        foreach(var group in plans.GroupBy(p=>(p.CameraId,p.Kind,p.EncounterRevision)))
        {
            var sample=group.First();string id=$"landmark:{sample.CameraId}:{sample.Kind}:{sample.EncounterRevision}";
            bool road=frame is not null&&sample.DistanceKind==WarningDistanceKind.Road;
            // Preserve the producer's route-length lower bound across unknown map
            // gaps; a physically close camera may still lie after a long detour.
            double distance=Math.Max(sample.DistanceMeters,group.Where(p=>p.DistanceUntilTriggerMeters>0)
                .Select(p=>p.StageDistanceMeters+p.DistanceUntilTriggerMeters).DefaultIfEmpty(0).Max());
            input.Add(new(id,CameraChain(sample.Kind,sample.CameraId),playerAlong+sample.DistanceMeters,road?playerAlong+sample.DistanceMeters:null,
                meters=>PlannedSpeechAnnouncer.DistanceText(meters,sample.SpeedLimitKph,sample.Kind),
                DynamicDistance:!road,IncludeTwoHundred:sample.Kind==CameraWarningKind.Calibrated,DistanceLowerBoundMeters:distance,
                PhysicalEnd:Boundary(sample.CameraId,sample.Kind))
                {Speech=meters=>PlannedSpeechAnnouncer.DistanceUtterance(meters,sample.SpeedLimitKph,sample.Kind).Content});
            kinds[id]=sample.DistanceKind;
        }
        foreach(var passage in passages??[])
        {
            string id=$"landmark:{passage.CameraId}:{passage.Kind}:{passage.EncounterRevision}";
            input.RemoveAll(e=>e.Id==id);
            input.Add(new(id,CameraChain(passage.Kind,passage.CameraId),playerAlong,null,_=>"",Ended:true,
                PhysicalEnd:fixedReference ? new RouteSpeechEnd(playerAlong) : Boundary(passage.CameraId,passage.Kind)));
        }
        var retained = input.Select(e=>e.Id).ToHashSet(StringComparer.Ordinal);
        var deferred = !fixedReference ? [] : Timeline.Sources.FirstOrDefault(p=>p.Source=="landmarks")?.Events
            .Where(e=>e.Description=="camera" && !retained.Contains(e.Id))
            .Select(e=>e.Id).ToArray() ?? [];
        if(fixedReference || environmentFrame!=frame){environment.Rebase(input);environmentFrame=frame;}
        var plan=environment.Build("landmarks",playerAlong,input,Scheduler,snapshot.IsActive);
        Publish(new("landmarks",snapshot.SessionId,playerAlong,snapshot.IsActive,snapshot.ObservedAt,
            plan.Sequences.Select(s=>new SpeechSequence(s.Id,s.End,
                s.Events.Select(e=>e with{DistanceKind=kinds.GetValueOrDefault(e.Id)}).ToArray(),s.Triggers,s.Ended)).ToArray())
            {CoordinateFrame=frame,DeferredEventIds=deferred});
        SpeechEndBoundary? Boundary(string id,CameraWarningKind kind)
        {
            if (fixedReference) return null;
            var camera=observations?.FirstOrDefault(c=>c.Id==id);
            if(camera is null)return null;
            return kind==CameraWarningKind.Calibrated
                ?new CameraSpeechEnd(camera.MonitoredPosition,camera.TravelDirection)
                :new CameraSpeechEnd(camera.LocatorPosition);
        }
    }

    // Unknown proximity notices have no proven route order or monitoring boundary;
    // they cannot be predecessors of calibrated road-camera events or each other.
    private static string CameraChain(CameraWarningKind kind,string cameraId)
        =>kind==CameraWarningKind.Calibrated?"camera":"uncalibrated-proximity:"+cameraId;
    public void ClearSource(string source)
    {
        cache?.InvalidateRequests(PreparationChannel,source+"\u001f");
        var ids=Timeline.Sources.FirstOrDefault(p=>p.Source==source)?.Events.Select(e=>e.Id).ToArray()??[];
        playback?.Withdraw(source,ids);Scheduler.ForgetEvents(source,ids);Timeline.Clear(source);
    }
    public void Suspend(string source)
    {
        Timeline.Suspend(source);
        cache?.InvalidateRequests(PreparationChannel,source+"\u001f");
    }
    internal void ClearPreparation() => cache?.ClearPlan(PreparationChannel);
    public void UpdateProgress(string source,string sessionId,double along,DateTimeOffset observedAt,bool active)
        =>Timeline.UpdateProgress(source,sessionId,along,observedAt,active);
    public void ObservePassage(string source,string eventPrefix,DateTimeOffset observedAt)
        =>Timeline.ObservePassage(source,eventPrefix,observedAt);
    public void Observe(GameDataSnapshot data,DateTimeOffset now,bool processJourney=true)
    {
        var route = ObserveFrame(data, now);
        if(processJourney) UpdateJourney(data, now, route);
    }

    internal bool ContinuesRoute(GameDataSnapshot data)
        =>activeRouteContinuity is {} continuity&&data.NavigationRoute.ContinuityGeneration==continuity
            &&data.NavigationRoute.HasSameSource(routes.Current)
            &&data.NavigationRoute.FullRoute.Availability==RouteAvailability.Available;

    internal void ResumeRouteSession(GameDataSnapshot data)
    {
        string? previous=session;
        session=data.SessionId;
        journey.ResumeAfterFerry(session);
        Timeline.ResumeAfterFerry(session);
        Scheduler.ResumeAfterFerry(session);
        routes.ResumeAfterFerry(session);
        if(data.FerryArrival is {} arrival&&arrival.PreviousSessionId==previous&&arrival.CurrentSessionId==session)
            log("Confirmed ferry arrival: "+arrival.SourceId+" to "+arrival.TargetId+"; the original journey and its pending speech continue.");
    }

    internal NavigationRouteState ObserveFrame(GameDataSnapshot data,DateTimeOffset now)
    {
        EnsureSession(data.SessionId);
        var route = IsPositionUsable(data,now) ? RouteFor(data) : routes.Current;
        bool knownRunning=data.Vehicle is {SdkActive:true,Paused:false};
        if(data.PositionSignal.IsWeak&&knownRunning)
        {
            weakSignalId = "weak:" + data.PositionSignal.Episode;
            Notify(SignalSource,data.SessionId,new(weakSignalId, WeakSignal.Text) {Content = WeakSignal.Content});
        }
        else if(knownRunning && !data.PositionSignal.IsWeak && weakSignalId is { } recovered)
        {
            playback?.End(SignalSource, "notification:" + recovered);
            weakSignalId = null;
        }
        if (knownRunning && AnalysisAudioReady is null)
            cache?.UpdateRequests(SignalSource, [new(WeakSignal.Text, WeakSignal, false, -5, null, 0)]);
        else cache?.ClearPlan(SignalSource);
        return route;
    }
    internal void UpdateJourney(GameDataSnapshot data,DateTimeOffset now,NavigationRouteState route)
    {
        var lifecycle=journey.Update(data,now,route);
        if(lifecycle.Ended)
        {
            pendingJourney = null;
            activeRouteContinuity = null;
            ResetSpeechPlans();
            journeyEndedAt = data.Vehicle!.ReceivedAt;
            var speech = NavigationJourneyPrompts.Ended;
            Notify(NavigationJourneyTracker.Source,data.SessionId,new(lifecycle.Notice!.Id,speech.Text) {Content=speech.Content});
            return;
        }
        if(lifecycle.Notice is {} request)
        {
            pendingJourney = request.Kind==NavigationJourneyNoticeKind.Replanned && suppressReplanNotice ? null : request;
            nextJourneyEstimate = default;
            journeyEstimateFailure = null;
        }
        if(pendingJourney is not null&&data.IsVehicleUsable&&data.Vehicle is {SdkActive:true,Paused:false,IsFinite:true,SpeedMetersPerSecond:>=-.1} pose
            &&now>=pose.ReceivedAt&&now-pose.ReceivedAt<=TimeSpan.FromSeconds(2)&&route.Availability==RouteAvailability.Available&&now>=nextJourneyEstimate)
        {
            var estimate=JourneyEstimateProvider?.Invoke(route);
            if(estimate is not null)
            {
                if(estimate.Ready)
                {
                    var speech=NavigationJourneyPrompts.Utterance(pendingJourney.Kind,estimate.WorldMeters!.Value,estimate.RealSeconds!.Value);
                    Notify(NavigationJourneyTracker.Source,data.SessionId,new(pendingJourney.Id,speech.Text)
                        {Content=speech.Content,IsJourneyReplan=pendingJourney.Kind==NavigationJourneyNoticeKind.Replanned});pendingJourney=null;
                }
                else
                {
                    nextJourneyEstimate=now.AddSeconds(5);
                    if(journeyEstimateFailure!=estimate.Failure)log("Journey estimate is temporarily unavailable: "+estimate.Failure);
                    journeyEstimateFailure=estimate.Failure;
                }
            }
        }
    }
    internal void BeginFrame() => playback?.BeginUpdate();

    internal void RefreshSpeechWording(Func<SpeechUtterance, SpeechUtterance> select)
    {
        Timeline.RefreshSpeechWording(select);
        playback?.RefreshResources(select);
    }

    internal bool IsJourneyEndFrame(GameDataSnapshot data) =>
        journeyEndedAt is { } ended && ended == data.Vehicle?.ReceivedAt;

    public void Tick(GameDataSnapshot data,DateTimeOffset now)
    {
        EnsureSession(data.SessionId);
        if(!IsPositionUsable(data,now)||IsJourneyEndFrame(data))
        {
            latest=[];
            playback?.ApplyBatch(latest,true,[]);
            if(playback is null)ClearPreparation();
            return;
        }
        latest=[];
        try
        {
        latest=Scheduler.Update(Timeline,now,data.Vehicle!.SpeedMetersPerSecond,null,false,AnalysisAudioReady);
        foreach(var result in latest)
        {
            if(result.Disposition==TriggerDisposition.Ended){log("Speech sequence ended: "+result.Event.SequenceId);continue;}
            if(result.Disposition!=TriggerDisposition.Queued)continue;
            var t=result.Trigger;
            var item=QueuedGuidanceSpeech.From(result);
            lastQueued[result.Source]=t.Text;
            log("Speech trigger queued: "+t.Text+" event="+result.Event.Id+" trigger="+t.Id);
            Queued?.Invoke(item);
        }
        }
        finally
        {
            var planned=PreparationRequests(now);
            if(playback is not null)playback.ApplyBatch(latest,true,planned);
            else cache?.UpdateRequests(PreparationChannel,planned);
        }
    }
    internal const string PreparationChannel="guidance-preparation";
    internal static string PreparationId(string source,string triggerId)=>source+"\u001f"+triggerId;
    private IReadOnlyList<SpeechPreparationRequest> PreparationRequests(DateTimeOffset now)
    {
        if(cache is null)return [];
        var requests=new List<SpeechPreparationRequest>();
        foreach(var point in Scheduler.PreparationPoints(Timeline,now))
        {
            var trigger=point.Trigger;
            string id=PreparationId(point.Source,trigger.Id);
            double along=trigger.Window?.StartAlongMeters??trigger.AlongMeters;
            requests.Add(new(id,new(trigger.Text,trigger.Content),false,trigger.Priority,point.Distance,requests.Count)
                {ExpectedAtAlongMeters=along,ResourceVersion=cache.ResourceVersion});
        }
        return requests;
    }

    private void EnsureSession(string value)
    {if(session!=value)ResetForSession(value);}
    internal void ResetForSession(string? value)
    {
        Reset();
        session = value;
    }
    public void Reset()
    {
        ResetSpeechPlans();
        pendingJourney = null;
        journey.Reset();
        routes.Reset();
        activeRouteContinuity = null;
        journeyEndedAt = null;
        session = null;
        nextJourneyEstimate = default;
        journeyEstimateFailure = null;
        suppressReplanNotice = false;
    }

    private bool ResetSpeechPlans(bool replanning = false)
    {
        bool recentlyStarted;
        lock(gate)
        {
            recentlyStarted = playback?.ResetPlan(replanning) ?? false;
            playedBySource.Clear();
            lastPlayed = null;
        }
        Timeline.Reset();
        Scheduler.Reset();
        ClearPreparation();
        cache?.ClearPlan(SignalSource);
        latest = [];
        lastQueued.Clear();
        notifications.Clear();
        weakSignalId = null;
        environment.Reset();
        environmentFrame = null;
        return recentlyStarted;
    }

    internal static bool IsPositionUsable(GameDataSnapshot data, DateTimeOffset now) =>
        data.IsVehicleUsable && data.Vehicle is {SdkActive:true,Paused:false,IsFinite:true,SpeedMetersPerSecond:>=-.1} pose
        && now>=pose.ReceivedAt && now-pose.ReceivedAt<=TimeSpan.FromSeconds(2);
}
