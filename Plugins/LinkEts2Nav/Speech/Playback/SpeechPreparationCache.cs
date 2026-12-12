using System.Threading.Channels;
using System.Diagnostics;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Runtime;

/// <summary>The owning channel scopes the identity. The immutable utterance is its wording version.</summary>
public sealed record SpeechPreparationRequest(string Id, SpeechUtterance Utterance,
    bool Waiting, int Priority, double? ExpectedInMeters, long Order)
{
    public double? ExpectedAtAlongMeters { get; init; }
    internal long? ResourceVersion { get; init; }
}

public sealed record PreparedSpeechAudio(string File, string SpokenText, SpeechAudioSource Source, bool? CacheHit = null);

public sealed record SpeechPreparationResult(PreparedSpeechAudio? Audio, SpeechUnavailableReason? Unavailable, long ResourceVersion)
{
    public bool Current { get; init; } = true;
}

public interface ISpeechPreparationSynthesizer : ISpeechSynthesizer
{
    Task<PreparedSpeechAudio> PrepareAsync(SpeechUtterance utterance, CancellationToken cancellationToken);
}

internal sealed class SpeechResourcesChangedException : Exception;

/// <summary>Shared text/audio cache with independent plans. Synthesis completion never plays audio.</summary>
public sealed class SpeechPreparationCache : IAsyncDisposable
{
    private readonly ISpeechSynthesizer synthesizer;
    private readonly Action<string> play;
    private readonly Action<string> log;
    private readonly CancellationTokenSource stop;
    private readonly Channel<bool> changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly object gate = new();
    private readonly Dictionary<SpeechUtterance, PreparedSpeechAudio> ready = [];
    private readonly Dictionary<SpeechUtterance, SpeechUnavailableReason> unavailable = [];
    private readonly Dictionary<string, SpeechPreparationRequest[]> plans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> recordings = new(StringComparer.Ordinal);
    private IReadOnlySet<string>? composedRecordings;
    private readonly Task worker;
    private long audioVersion;
    private readonly SpeechUsageCollector? usage;
    public event Action? CacheChanged;
    public bool IsStopped => stop.IsCancellationRequested;
    internal long ResourceVersion { get { lock (gate) return audioVersion; } }

    public SpeechPreparationCache(ISpeechSynthesizer synthesizer, Action<string> play,
        Action<string>? log = null, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? preGenerated = null,SpeechUsageCollector? usage=null)
    {
        this.usage=usage;
        this.synthesizer = synthesizer;
        this.play = play;
        this.log = log ?? (_ => { });
        if (preGenerated is not null)
            foreach (var entry in preGenerated) recordings.Add(entry.Key,entry.Value);
        composedRecordings = (preGenerated as SpeechRecordingFiles)?.Composed;
        usage?.SetExactPack(recordings.Keys);
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        worker = Task.Run(PrepareAsync);
    }
    /// <summary>Preparation faults are worker failures, not ordinary failed-text results.</summary>
    public void ThrowIfFaulted()
    {
        if(worker.IsCompleted)worker.GetAwaiter().GetResult();
    }

    public void UpdatePlan(string channel, IReadOnlyList<string> texts, int priority = 0)
        => UpdateRequests(channel, texts.Distinct(StringComparer.Ordinal)
            .Select((text, index) => new SpeechPreparationRequest(text, new(text), false, priority, null, index)).ToArray());

    public void UpdateRequests(string channel, IReadOnlyList<SpeechPreparationRequest> requests)
        => UpdateRequests(channel,requests,null,null);

    internal void UpdateRequests(string channel, IReadOnlyList<SpeechPreparationRequest> requests,
        string? otherChannel, IReadOnlyList<SpeechPreparationRequest>? otherRequests)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ThrowIfFaulted();
        if (IsStopped) return;
        var snapshot = requests.ToArray();
        bool updated;
        lock (gate)
        {
            updated = ReplaceRequests(channel,snapshot);
            if(otherChannel is not null)updated |= ReplaceRequests(otherChannel,otherRequests!.ToArray());
            foreach(var request in snapshot.Concat(otherRequests??[]))
                if(ready.TryGetValue(request.Utterance.AudioKey,out var audio)&&!File.Exists(audio.File))
                {
                    ready.Remove(request.Utterance.AudioKey);
                    updated=true;
                }
        }
        if (updated) changed.Writer.TryWrite(true);
    }

    private bool ReplaceRequests(string channel,SpeechPreparationRequest[] snapshot)
    {
        if(snapshot.Length==0)return plans.Remove(channel);
        if(plans.TryGetValue(channel,out var previous)&&previous.SequenceEqual(snapshot))return false;
        plans[channel]=snapshot;
        return true;
    }

    public void ClearPlan(string channel) { lock (gate) plans.Remove(channel); }

    internal void InvalidateRequests(string channel,string idPrefix)
    {
        lock(gate)
            if(plans.TryGetValue(channel,out var requests))
                ReplaceRequests(channel,requests.Where(request=>!request.Id.StartsWith(idPrefix,StringComparison.Ordinal)).ToArray());
    }

    internal void InvalidateRequests(string channel,IReadOnlySet<string> ids)
    {
        lock(gate)
            if(plans.TryGetValue(channel,out var requests))
                ReplaceRequests(channel,requests.Where(request=>!ids.Contains(request.Id)).ToArray());
    }

    public void ReplacePreparedAudio(IReadOnlyDictionary<string,string> files, Action replaceSynthesizer)
    {
        ThrowIfFaulted();
        lock (gate)
        {
            replaceSynthesizer();
            audioVersion++;
            ready.Clear();
            recordings.Clear();
            unavailable.Clear();
            foreach (var entry in files) recordings.Add(entry.Key,entry.Value);
            composedRecordings = (files as SpeechRecordingFiles)?.Composed;
            usage?.SetExactPack(recordings.Keys);
        }
        changed.Writer.TryWrite(true);
        CacheChanged?.Invoke();
    }

    public SpeechPreparationResult GetResult(SpeechUtterance utterance)
    {
        ThrowIfFaulted();
        lock (gate) return Result(utterance);
    }

    public SpeechPreparationResult GetResult(string channel,string id,SpeechUtterance wordingVersion)
    {
        ThrowIfFaulted();
        lock (gate)
            return plans.TryGetValue(channel,out var requests)&&requests.Any(request=>request.Id==id&&request.Utterance==wordingVersion
                && (request.ResourceVersion is null || request.ResourceVersion == audioVersion))
                ? Result(wordingVersion)
                : new(null,null,audioVersion){Current=false};
    }

    private SpeechPreparationResult Result(SpeechUtterance utterance)
    {
        var audio = FindAudio(utterance);
        if (audio is not null) return new(audio,null,audioVersion);
        if (unavailable.TryGetValue(utterance.AudioKey,out var reason)) return new(null,reason,audioVersion);
        changed.Writer.TryWrite(true);
        return new(null,null,audioVersion);
    }

    // Caller holds gate. Deleted files are eligible for preparation again.
    private PreparedSpeechAudio? FindAudio(SpeechUtterance utterance)
    {
        if (DirectRecording(utterance) is { } recording)
            return new(recording,utterance.Text,composedRecordings?.Contains(utterance.Text) == true
                ? SpeechAudioSource.RecordedFragments : SpeechAudioSource.Recording);
        if (!ready.TryGetValue(utterance.AudioKey,out var audio)) return null;
        if (File.Exists(audio.File)) return audio;
        ready.Remove(utterance.AudioKey);
        return null;
    }

    private string? DirectRecording(SpeechUtterance utterance)
    {
        if (!recordings.TryGetValue(utterance.Text, out var file) || !File.Exists(file)) return null;
        // The structured worker must perform the same yard-name check as offline replay.
        return synthesizer is ISpeechPreparationSynthesizer && utterance.HasYardName ? null : file;
    }

    internal Task? StartPlayback(long requestedVersion, SpeechPreparationResult result, Func<Task> start)
    {
        lock (gate) return result.Current && requestedVersion == audioVersion && result.ResourceVersion == audioVersion ? start() : null;
    }

    public bool IsReady(string text) => GetResult(new(text)).Audio is not null;
    internal bool IsUnavailable(string text) => GetResult(new(text)).Unavailable.HasValue;
    public bool TryGetAudio(string text, out string file) => TryGetAudio(text,out file,out _);
    public bool TryGetAudio(string text, out string file, out bool isExactPack)
    {
        var audio = GetResult(new(text)).Audio;
        file = audio?.File ?? "";
        isExactPack = audio?.Source == SpeechAudioSource.Recording && audio.SpokenText == text;
        return audio is not null;
    }

    public bool TryAnnounce(string text, string context = "warning")
    {
        var audio = GetResult(new(text)).Audio;
        if (audio is null || IsStopped) return false;
        play(audio.File);
        log("TTS " + context + " submitted for playback: " + audio.SpokenText + " file=" + audio.File);
        return true;
    }

    private SpeechUtterance? NextUtterance() => plans.Values.SelectMany(plan => plan)
        .Where(request => request.ResourceVersion is null || request.ResourceVersion == audioVersion)
        .OrderByDescending(request => request.Waiting)
        .ThenBy(request => request.Waiting ? request.Priority : 0)
        .ThenBy(request => request.Waiting ? 0 : request.ExpectedInMeters ?? double.PositiveInfinity)
        .ThenBy(request => request.Waiting ? 0 : request.Priority)
        .ThenBy(request => request.Order)
        .Select(request => request.Utterance)
        .FirstOrDefault(utterance => !ready.ContainsKey(utterance.AudioKey)
            && !unavailable.ContainsKey(utterance.AudioKey)
            && DirectRecording(utterance) is null);

    private async Task PrepareAsync()
    {
        var reportedUnavailable = new HashSet<SpeechUnavailableReason>();
        try
        {
            while (await changed.Reader.WaitToReadAsync(stop.Token))
            {
                while (changed.Reader.TryRead(out _)) { }
                while (!stop.IsCancellationRequested)
                {
                    SpeechUtterance? utterance;
                    long version;
                    lock (gate) { version = audioVersion; utterance = NextUtterance(); }
                    if (utterance is null) break;
                    var preparation = Stopwatch.StartNew();
                    log("Preparing speech: " + utterance.Text);
                    PreparedSpeechAudio audio;
                    try
                    {
                        audio = synthesizer is ISpeechPreparationSynthesizer service
                            ? await service.PrepareAsync(utterance, stop.Token)
                            : new(await synthesizer.SynthesizeAsync(utterance.Text, stop.Token),utterance.Text,
                                SpeechAudioSource.LocalSynthesis,(synthesizer as ISpeechSynthesisDiagnostics)?.LastCacheHit);
                    }
                    catch (SpeechResourcesChangedException)
                    {
                        usage?.Prepared(utterance.Text,preparation.Elapsed.TotalMilliseconds,null,cancelled:true);
                        continue;
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        usage?.Prepared(utterance.Text,preparation.Elapsed.TotalMilliseconds,null,cancelled:true);
                        break;
                    }
                    catch (SpeechUnavailableException issue)
                    {
                        usage?.Prepared(utterance.Text,preparation.Elapsed.TotalMilliseconds,null,failed:true);
                        lock (gate)
                        {
                            if (version != audioVersion) continue;
                            unavailable[utterance.AudioKey] = issue.Reason;
                        }
                        if (reportedUnavailable.Add(issue.Reason))
                            log(issue.Message);
                        CacheChanged?.Invoke();
                        continue;
                    }
                    catch
                    {
                        usage?.Prepared(utterance.Text,preparation.Elapsed.TotalMilliseconds,null,failed:true);
                        throw;
                    }
                    bool stale;
                    lock (gate)
                    {
                        stale = version != audioVersion || stop.IsCancellationRequested;
                        if (!stale) ready[utterance.AudioKey] = audio;
                    }
                    usage?.Prepared(audio.SpokenText,preparation.Elapsed.TotalMilliseconds,audio.CacheHit,cancelled:stale);
                    if (stale) continue;
                    log("Speech ready: " + audio.SpokenText + " file=" + audio.File);
                    CacheChanged?.Invoke();
                }
            }
        }
        catch (OperationCanceledException error) when (stop.IsCancellationRequested&&error.CancellationToken==stop.Token) { }
    }

    public async ValueTask DisposeAsync()
    {
        try{stop.Cancel();}
        finally
        {
            changed.Writer.TryComplete();
            try{await worker.ConfigureAwait(false);}
            finally
            {
                try{await synthesizer.DisposeAsync();}
                finally{stop.Dispose();}
            }
        }
    }
}
