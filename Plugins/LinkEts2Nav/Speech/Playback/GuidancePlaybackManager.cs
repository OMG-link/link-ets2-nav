using System.Threading.Channels;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Core;
using System.Diagnostics;

namespace LinkEts2Nav.Runtime;

public interface IGuidanceAudioPlayer
{
    Task PlayAsync(string file,CancellationToken cancellationToken);
}

public sealed record QueuedGuidanceSpeech(string Source,string EventId,string TriggerId,
    double SequenceOrder,int Priority,string Text)
{
    public string? SpeechSequenceId { get; init; }
    public SpeechContent? Content { get; init; }
    internal SpeechUtterance Utterance => new(Text,Content);
    internal bool IsJourneyReplan { get; init; }
    internal long ResourceVersion { get; init; }
    public bool IsNotification { get; init; }
    public string? Stage {get;init;}
    public string? EventDescription {get;init;}
    public string SequenceId => SpeechSequenceId ?? EventId;
    public static QueuedGuidanceSpeech From(GuidanceTriggerResult result)
        =>new(result.Source,result.Event.Id,result.Trigger.Id,result.Trigger.SequenceOrder,result.Trigger.Priority,result.Trigger.Text)
            {SpeechSequenceId=result.Event.SequenceId,Stage=result.Trigger.Kind.ToString(),EventDescription=result.Event.Description.StartsWith("uncalibrated-proximity:",StringComparison.Ordinal)
                ?"uncalibrated-proximity":result.Event.Description,Content=result.Trigger.Content};
}

public sealed record GuidancePlaybackReceipt(long Sequence, DateTimeOffset At, string Source, string EventId,
    string TriggerId, string RequestedText, string? SpokenText, SpeechPlaybackOrigin Origin, bool Completed)
{
    internal long PlanGeneration { get; init; }
    public required SpeechUtterance Original { get; init; }
    public string? Stage { get; init; }
    public SpeechAudioSource? AudioSource { get; init; }
    public SpeechUnavailableReason? UnavailableReason { get; init; }
}

/// <summary>Owns pending playback, priority and same-event replacement. Preparation never plays.</summary>
public sealed class GuidancePlaybackManager:IAsyncDisposable
{
    private sealed record PlaybackJob(QueuedGuidanceSpeech Speech, long Generation,
        SpeechPreparationResult Result, SpeechPlaybackOrigin Origin, Task Playing);
    private const string PreparationChannel="guidance-playback";
    private static string RequestId(QueuedGuidanceSpeech speech)=>speech.Source+"\u001f"+speech.TriggerId;
    private readonly Queue<GuidancePlaybackReceipt> recentPlayback = new();
    private long playbackSequence;
    private readonly object gate=new();
    private readonly SpeechPlaybackCoverage coverage=new();
    private readonly Dictionary<(string,string),(QueuedGuidanceSpeech Speech,long Order,long EnqueuedAt)> pending=[];
    private readonly Dictionary<(string,string),QueuedGuidanceSpeech> latest=[];
    private readonly Channel<bool> changed=Channel.CreateBounded<bool>(new BoundedChannelOptions(1){FullMode=BoundedChannelFullMode.DropWrite,SingleReader=true});
    private readonly CancellationTokenSource stop;
    private readonly SpeechPreparationCache? cache;
    private readonly IGuidanceAudioPlayer player;
    private readonly Func<string?> fallback;
    private readonly Action<string> log;
    private readonly Task worker;
    private long order,generation;
    private readonly TimeProvider clock;
    private long? lastReplanStarted;
    private bool active=true,updateHeld;
    private readonly SpeechUsageCollector? usage;
    public event Action<QueuedGuidanceSpeech>? Played;
    internal event Action<QueuedGuidanceSpeech, GuidancePlaybackReceipt>? PlaybackCompleted;
    internal IReadOnlyList<GuidancePlaybackReceipt> RecentPlayback
    {
        get { lock(gate) return recentPlayback.ToArray(); }
    }

    public IReadOnlyList<QueuedGuidanceSpeech> Pending
    {get{lock(gate)return pending.Values.OrderBy(p=>p.Speech.Priority).ThenBy(p=>p.Order).Select(p=>p.Speech).ToArray();}}

    public GuidancePlaybackManager(SpeechPreparationCache? cache,IGuidanceAudioPlayer player,
        Func<string?> fallback,Action<string>? log=null,CancellationToken cancellationToken=default,SpeechUsageCollector? usage=null, TimeProvider? clock=null)
    {
        this.usage=usage;
        this.clock=clock??TimeProvider.System;
        this.cache=cache;this.player=player;this.fallback=fallback;this.log=log??(_=>{});
        stop=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if(cache is not null)cache.CacheChanged+=Wake;
        worker=Task.Run(RunAsync);
    }
    /// <summary>The owning driver observes unexpected playback or callback failures.</summary>
    public void ThrowIfFaulted()
    {
        cache?.ThrowIfFaulted();
        if(worker.IsCompleted)worker.GetAwaiter().GetResult();
    }
    public void SetActive(bool value){lock(gate)active=value;Wake();}
    /// <summary>Prevent the playback worker from starting a stale item while a sample is being planned.</summary>
    public void BeginUpdate(){lock(gate)updateHeld=true;}
    public void ApplyBatch(IReadOnlyList<GuidanceTriggerResult> results,bool isActive)
    {
        ApplyBatch(results,isActive,null);
    }
    internal void ApplyBatch(IReadOnlyList<GuidanceTriggerResult> results,bool isActive,IReadOnlyList<SpeechPreparationRequest>? planned)
    {
        lock(gate)
        {
            foreach(var result in results)
            {
                if(result.Disposition==TriggerDisposition.Ended)
                {
                    EndLocked(result.Source,result.Event.SequenceId);
                }
                else if(result.Disposition==TriggerDisposition.Queued)
                {
                    EnqueueLocked(QueuedGuidanceSpeech.From(result));
                }
            }
            active=isActive;updateHeld=false;
            PreparePending(planned);
        }
        Wake();
    }
    /// <summary>One-shot notifications have no fabricated route end or trigger point.</summary>
    public void Notify(string source,GuidanceNotification notification)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Text);
        string id="notification:"+notification.Id;
        lock(gate)EnqueueLocked(new(source,id,id,0,notification.Priority,notification.Text)
            {IsNotification=true,IsJourneyReplan=notification.IsJourneyReplan,Stage="Notification",Content=notification.Content});
        PreparePending();Wake();
    }
    private void EnqueueLocked(QueuedGuidanceSpeech speech)
    {
        if(stop.IsCancellationRequested||speech.Text.Length==0||coverage.IsFinished(speech)||coverage.IsSpoken(speech.Source,speech.TriggerId))return;
        speech = speech with { ResourceVersion = cache?.ResourceVersion ?? 0 };
        var key=(speech.Source,speech.SequenceId);
        if(latest.TryGetValue(key,out var previous)&&speech.SequenceOrder<previous.SequenceOrder)return;
        if(pending.TryGetValue(key,out var existing)&&existing.Speech.TriggerId==speech.TriggerId)
            pending[key]=(speech,existing.Order,existing.EnqueuedAt);
        else
        {
            if(previous is not null&&speech.SequenceOrder==previous.SequenceOrder)return;
            if(existing.Speech is not null)usage?.Superseded(existing.Speech.Text);
            pending[key]=(speech,++order,Stopwatch.GetTimestamp());
            usage?.Enqueued(speech);
        }
        latest[key]=speech;
    }
    public void Refresh(string source,IReadOnlyList<SpeechTrigger> triggers)
    {
        lock(gate)
        {
            var texts=triggers.ToDictionary(t=>t.Id,StringComparer.Ordinal);
            foreach(var key in latest.Keys.Where(k=>k.Item1==source).ToArray())
            {
                var previous=latest[key];
                if(!texts.TryGetValue(previous.TriggerId,out var point)||point.Text.Length==0)continue;
                var revised=previous with{Text=point.Text,Content=point.Content};
                latest[key]=revised;
                if(pending.TryGetValue(key,out var item))
                {
                    if(item.Speech.Utterance!=revised.Utterance)usage?.Reworded(point.Text);
                    pending[key]=(revised,item.Order,item.EnqueuedAt);
                }
            }
        }
        PreparePending();Wake();
    }

    internal void RefreshResources(Func<SpeechUtterance, SpeechUtterance> select)
    {
        lock (gate)
        {
            long version = cache?.ResourceVersion ?? 0;
            foreach (var (key, previous) in latest.ToArray())
            {
                var cue = select(previous.Utterance);
                var revised = previous with { Text = cue.Text, Content = cue.Content, ResourceVersion = version };
                latest[key] = revised;
                if (!pending.TryGetValue(key, out var item)) continue;
                if (item.Speech.Utterance != cue) usage?.Reworded(cue.Text);
                pending[key] = (revised, item.Order, item.EnqueuedAt);
            }
        }
        PreparePending();
        Wake();
    }
    // Route replacement explicitly withdraws affected events; normal map windows do not erase queued audio.
    public void Withdraw(string source,IEnumerable<string> eventIds)
    {
        var ids=eventIds.ToHashSet(StringComparer.Ordinal);
        lock(gate)
        {
            foreach(var key in pending.Where(p=>p.Key.Item1==source&&ids.Contains(p.Value.Speech.EventId)).Select(p=>p.Key).ToArray())
            {usage?.Withdrawn(pending[key].Speech.Text);pending.Remove(key);}
            foreach(var key in latest.Where(p=>p.Key.Item1==source&&ids.Contains(p.Value.EventId)).Select(p=>p.Key).ToArray())latest.Remove(key);
        }
        PreparePending();Wake();
    }
    internal void End(string source, string sequence)
    {
        lock(gate)EndLocked(source,sequence);
        PreparePending();
        Wake();
    }

    private void EndLocked(string source, string sequence)
    {
        coverage.End(source,sequence);
        var key = (source,sequence);
        if(pending.Remove(key,out var removed))usage?.Withdrawn(removed.Speech.Text);
        latest.Remove(key);
    }

    public void Reset() => ResetPlan(replanning: false);

    internal bool ResetPlan(bool replanning)
    {
        bool recentlyStarted;
        lock(gate)
        {
            recentlyStarted = replanning && lastReplanStarted is { } started
                && clock.GetElapsedTime(started)<TimeSpan.FromSeconds(5);
            if(!replanning)lastReplanStarted=null;
            foreach(var item in pending.Values)usage?.Withdrawn(item.Speech.Text);
            pending.Clear();
            latest.Clear();
            coverage.Reset();
            recentPlayback.Clear();
            generation++;
            if(!replanning)updateHeld=false;
        }
        PreparePending();
        Wake();
        return recentlyStarted;
    }

    internal bool IsCurrent(GuidancePlaybackReceipt receipt)
    {
        lock(gate)return receipt.PlanGeneration==generation;
    }

    private void PreparePending(IReadOnlyList<SpeechPreparationRequest>? planned=null)
    {
        if(cache is null)return;
        lock(gate)
        {
            var requests=new List<SpeechPreparationRequest>();
            foreach(var item in pending.Values)
            {
                var speech=item.Speech;
                requests.Add(new(RequestId(speech),speech.Utterance,true,speech.Priority,null,item.Order)
                    { ResourceVersion = speech.ResourceVersion });
            }
            cache.UpdateRequests(PreparationChannel,requests,
                planned is null?null:GuidanceCoordinator.PreparationChannel,planned);
        }
    }
    private void Wake()=>changed.Writer.TryWrite(true);
    // Start under the same lock as withdrawal and wording updates.
    private PlaybackJob? SelectNext()
    {
        if(!active||updateHeld)return null;
        foreach(var item in pending.Values.OrderBy(p=>p.Speech.Priority).ThenBy(p=>p.Order))
        {
            var speech=item.Speech;
            if (cache is not null && speech.ResourceVersion != cache.ResourceVersion) continue;
            var result=cache?.GetResult(PreparationChannel,RequestId(speech),speech.Utterance)??new(null,SpeechUnavailableReason.Disabled,0);
            if(!result.Current)continue;
            var audio=result.Audio;
            string? file=audio?.File;
            var origin=SpeechPlaybackOrigin.Fallback;
            if(audio is not null)
                origin=audio.Source==SpeechAudioSource.Recording&&audio.SpokenText==speech.Text
                    ?SpeechPlaybackOrigin.ExactPack:SpeechPlaybackOrigin.Prepared;
            else if(result.Unavailable.HasValue)file=fallback();
            if(file is null)continue;
            // Defer synchronous implementations' exceptions to the playback loop's normal recovery.
            async Task Start() => await player.PlayAsync(file,stop.Token).ConfigureAwait(false);
            double waited=Stopwatch.GetElapsedTime(item.EnqueuedAt).TotalMilliseconds;
            var playing=cache is null?Start():cache.StartPlayback(speech.ResourceVersion,result,Start);
            if(playing is null){Wake();return null;}
            if(speech.IsJourneyReplan)lastReplanStarted=clock.GetTimestamp();
            pending.Remove((speech.Source,speech.SequenceId));
            usage?.Waited(audio?.SpokenText??speech.Text,waited);
            return new(speech,generation,result,origin,playing);
        }
        return null;
    }

    private GuidancePlaybackReceipt RecordPlayback(PlaybackJob job, bool completed)
    {
        if (recentPlayback.Count == 16) recentPlayback.Dequeue();
        var receipt = new GuidancePlaybackReceipt(++playbackSequence, DateTimeOffset.UtcNow, job.Speech.Source, job.Speech.EventId,
            job.Speech.TriggerId, job.Speech.Text, completed ? job.Result.Audio?.SpokenText : null, job.Origin, completed)
            {PlanGeneration=job.Generation,Original=job.Speech.Utterance,Stage=job.Speech.Stage,AudioSource=job.Result.Audio?.Source,UnavailableReason=job.Result.Unavailable};
        recentPlayback.Enqueue(receipt);
        return receipt;
    }

    private async Task RunAsync()
    {
        try
        {
            while(await changed.Reader.WaitToReadAsync(stop.Token))
            {
                while(changed.Reader.TryRead(out _)){}
                while(!stop.IsCancellationRequested)
                {
                    PlaybackJob? job;
                    lock(gate) job = SelectNext();
                    if(job is null)break;
                    PreparePending();
                    try
                    {
                        await job.Playing.ConfigureAwait(false);
                    }
                    catch(TimeoutException ex)
                    {
                        // The host does not report backend errors through its
                        // completion callback. A missing callback times out in
                        // Ets2LaGuidanceAudioPlayer; device recovery can retry it.
                        usage?.PlaybackFailed(job.Speech.Text);
                        bool current;
                        lock(gate)
                        {
                            current = job.Generation==generation;
                            if(current)RecordPlayback(job, completed: false);
                            var key=(job.Speech.Source,job.Speech.SequenceId);
                            if(job.Generation==generation&&!pending.ContainsKey(key)&&latest.TryGetValue(key,out var newest)&&newest.TriggerId==job.Speech.TriggerId)
                                pending[key]=(newest,++order,Stopwatch.GetTimestamp());
                        }
                        PreparePending();
                        if(current)
                        {
                            log("Speech playback timed out: "+ex.Message);
                            await Task.Delay(500,stop.Token).ConfigureAwait(false);
                        }
                        continue;
                    }
                    usage?.Played(job.Result.Audio?.SpokenText??job.Speech.Text,job.Origin,job.Result.Audio?.Source,
                        genericFallback:job.Result.Audio is {} recorded&&recorded.SpokenText!=job.Speech.Text,
                        content: job.Result.Audio?.SpokenText == job.Speech.Text ? job.Speech.Content : null);
                    GuidancePlaybackReceipt? receipt = null;
                    lock(gate)
                    {
                        if (job.Generation==generation) receipt = RecordPlayback(job, completed: true);
                        if(receipt is not null&&job.Result.Audio is not null)
                            coverage.Confirm(job.Speech);
                    }
                    PreparePending();
                    if(receipt is not null)
                    {
                        PlaybackCompleted?.Invoke(job.Speech, receipt);
                        log("Speech playback completed: "+(job.Result.Audio?.SpokenText??"alert tone")+" event="+job.Speech.EventId);
                        Played?.Invoke(job.Result.Audio is {} audio
                            ?job.Speech with{Text=audio.SpokenText,Content=null}:job.Speech);
                    }
                }
            }
        }
        catch(OperationCanceledException error)when(stop.IsCancellationRequested&&error.CancellationToken==stop.Token){}
    }
    public async ValueTask DisposeAsync()
    {
        if(cache is not null)cache.CacheChanged-=Wake;
        try{stop.Cancel();}
        finally
        {
            changed.Writer.TryComplete();
            try{await worker.ConfigureAwait(false);}
            finally
            {
                try{cache?.ClearPlan(PreparationChannel);}
                finally{stop.Dispose();}
            }
        }
    }
}
