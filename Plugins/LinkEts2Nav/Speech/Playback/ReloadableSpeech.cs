using LinkEts2Nav.Core;
using System.Collections.Frozen;
using LinkEts2Nav.Runtime.SpeechFiles;

namespace LinkEts2Nav.Runtime;

/// <summary>Swaps only speech resources; map, route progress and trigger consumption remain intact.</summary>
public sealed class ReloadableSpeech:ISpeechPreparationSynthesizer,ISpeechSynthesisDiagnostics
{
    private sealed class Generation(ISpeechSynthesizer worker)
    {
        public ISpeechSynthesizer Worker {get;}=worker;
        public CancellationTokenSource Stop {get;}=new();
        public TaskCompletionSource Drained {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Replaced;
        public Task? Retirement;public int Active;public bool Retiring;
    }
    public bool? LastCacheHit {get{lock(gate)return(worker.Worker as ISpeechSynthesisDiagnostics)?.LastCacheHit;}}
    private readonly SpeechOptions options;
    private readonly SpeechPackSettings settings;
    private readonly Func<SpeechOptions,ISpeechSynthesizer> create;
    private readonly Action<string>? log;
    private readonly object gate=new();
    private Generation worker;
    private sealed record Candidate(Generation Worker, SpeechPackResources Resources, IReadOnlySet<string> Names);
    private sealed record Preparation(SpeechPackSelection Selection, Task<Candidate> Result);
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task> retirements = [];
    private readonly KokoroNameIndex? nameIndex;
    private Preparation? preparation;
    private bool closed;
    private long revision;
    private IReadOnlySet<string> names;
    private IReadOnlyDictionary<string,string> fixedFiles;
    public IReadOnlySet<string> Names { get { lock(gate) return names; } }
    public IReadOnlyDictionary<string,string> Fixed { get { lock(gate) return fixedFiles; } }
    public ReloadableSpeech(SpeechOptions options,SpeechPackSettings settings,Action<string>? log=null,
        Func<SpeechOptions,ISpeechSynthesizer>? create=null)
    {
        this.options=options;this.settings=settings;this.log=log;this.create=create??(value=>new KokoroSpeechProcess(value));
        revision = settings.AttachRuntime();
        try
        {
            var (source, startup, restored) = settings.Recover(options.PackDirectory, log);
            nameIndex = KokoroNameIndex.Load(options, log);
            worker = new(this.create(WorkerOptions(startup.Directory)));
            fixedFiles = startup.Fixed;
            names = startup.Names.Keys.ToFrozenSet(StringComparer.Ordinal);
            if (startup.Id is not null)
            {
                if (!restored)
                    try { settings.RecordStartup(source, startup); }
                    catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
                    { log?.Invoke($"Could not save the restored speech pack selection: {error.Message}"); }
                settings.MarkActive(source);
            }
        }
        catch
        {
            nameIndex?.Dispose();
            stop.Dispose();
            settings.DetachRuntime();
            throw;
        }
    }

    private SpeechOptions WorkerOptions(string directory) => new()
    {
        Enabled=options.Enabled,PreparedSpeechOnly=options.PreparedSpeechOnly,ModelDirectory=options.ModelDirectory,
        WorkerPath=options.WorkerPath,CacheDirectory=options.CacheDirectory,Voice=options.Voice,
        Threads=options.Threads,PackDirectory=directory
    };

    internal bool CanSpeakName(PlaceSpeechValue name)
    {
        IReadOnlyDictionary<string, string> recordings;
        lock (gate)
        {
            if (closed) return false;
            recordings = fixedFiles;
        }
        string key = name.AudioKey;
        if (recordings.ContainsKey(key) && (recordings as SpeechRecordingFiles)?.Composed.Contains(key) != true)
            return true;
        return nameIndex?.CanSpeak(name.Text) == true;
    }

    public async Task<string> SynthesizeAsync(string text,CancellationToken token)
    {
        while(true)
        {
            try{return (await PrepareAsync(new(text),token).ConfigureAwait(false)).File;}
            catch(SpeechResourcesChangedException){}
        }
    }

    public async Task<PreparedSpeechAudio> PrepareAsync(SpeechUtterance utterance,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Generation selected;
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            selected=worker;
            selected.Active++;
        }
        using var request=CancellationTokenSource.CreateLinkedTokenSource(token,selected.Stop.Token);
        try
        {
            var audio=selected.Worker is ISpeechPreparationSynthesizer service
                ? await service.PrepareAsync(utterance,request.Token).ConfigureAwait(false)
                : new(await selected.Worker.SynthesizeAsync(utterance.Text,request.Token).ConfigureAwait(false),
                    utterance.Text,SpeechAudioSource.LocalSynthesis,(selected.Worker as ISpeechSynthesisDiagnostics)?.LastCacheHit);
            request.Token.ThrowIfCancellationRequested();
            if (selected.Replaced) throw new SpeechResourcesChangedException();
            return audio;
        }
        catch(OperationCanceledException) when(selected.Replaced && !token.IsCancellationRequested)
        { throw new SpeechResourcesChangedException(); }
        finally
        {
            lock(gate)
                if(--selected.Active==0&&selected.Retiring)selected.Drained.TrySetResult();
        }
    }

    internal Task PreparePending(CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (preparation is not null) return preparation.Result;
            if (settings.Pending is not { } selection || selection.Revision <= revision) return Task.CompletedTask;

            var result = Task.Run(() =>
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, selection.Token, stop.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                string id = selection.Resources?.Id ?? throw new InvalidOperationException("Pending speech pack has no validated resource version.");
                var resources = SpeechPackResources.LoadSelection(selection.Directory, settings.ResourceCache, id, cancellation.Token);
                var nextNames = resources.Names.Keys.ToFrozenSet(StringComparer.Ordinal);
                cancellation.Token.ThrowIfCancellationRequested();
                return new Candidate(new(create(WorkerOptions(resources.Directory))), resources, nextNames);
            });
            preparation = new(selection, result);
            return result;
        }
    }

    // Called only by the navigation loop at its resource switch point.
    public bool ApplyPending(SpeechPreparationCache queue, CancellationToken token = default)
    {
        for (int i = retirements.Count - 1; i >= 0; i--)
        {
            if (!retirements[i].IsCompleted) continue;
            Task completed = retirements[i];
            retirements.RemoveAt(i);
            completed.GetAwaiter().GetResult();
        }

        Preparation pending;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (preparation is not { Result.IsCompleted: true } ready)
            {
                PreparePending(token);
                return false;
            }
            pending = ready;
            preparation = null;
            revision = pending.Selection.Revision;
        }
        var selection = pending.Selection;
        Candidate? candidate = null;
        Generation? previous = null;
        bool committing = false;
        try
        {
            candidate = pending.Result.GetAwaiter().GetResult();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, selection.Token, stop.Token);
            queue.ReplacePreparedAudio(candidate.Resources.Fixed, () =>
            {
                lock (gate)
                {
                    committing = true;
                    if (closed) throw new OperationCanceledException("Navigation stopped; speech pack selection was cancelled.");
                    settings.Commit(selection, candidate.Resources, cancellation.Token, () =>
                    {
                        previous = worker;
                        previous.Replaced = true;
                        worker = candidate.Worker;
                        fixedFiles = candidate.Resources.Fixed;
                        names = candidate.Names;
                    });
                }
            });
            return true;
        }
        catch (Exception error)
        {
            selection.Completion.TrySetResult(error);
            if (previous is not null ||
                (!SpeechPackFormat.IsReadFailure(error) && error is not OperationCanceledException) ||
                (candidate is not null && !committing)) throw;
            log?.Invoke($"Could not switch to speech pack {selection.Directory}: {error.Message}");
            return false;
        }
        finally
        {
            if (previous is not null) retirements.Add(Retire(previous));
            else if (candidate is not null) retirements.Add(Retire(candidate.Worker));
        }
    }

    private Task Retire(Generation generation)
    {
        lock(gate)
        {
            if(generation.Retirement is {} retirement)return retirement;
            generation.Retiring=true;
            if(generation.Active==0)generation.Drained.TrySetResult();
            return generation.Retirement=Task.Run(async()=>
            {
                // Cancellation callbacks run without the state gate held.
                try{generation.Stop.Cancel();}
                finally
                {
                    try{await generation.Drained.Task.ConfigureAwait(false);}
                    finally
                    {
                        try{await generation.Worker.DisposeAsync().ConfigureAwait(false);}
                        finally{generation.Stop.Dispose();}
                    }
                }
            });
        }
    }
    public async ValueTask DisposeAsync()
    {
        Preparation? pending;
        lock (gate)
        {
            closed = true;
            pending = preparation;
        }
        stop.Cancel();
        try
        {
            if (pending is not null)
            {
                try { retirements.Add(Retire((await pending.Result.ConfigureAwait(false)).Worker)); }
                catch (Exception error) when (SpeechPackFormat.IsReadFailure(error) || error is OperationCanceledException)
                {
                    pending.Selection.Completion.TrySetResult(error);
                }
            }
        }
        finally
        {
            retirements.Add(Retire(worker));
            try { await Task.WhenAll(retirements).ConfigureAwait(false); }
            finally
            {
                nameIndex?.Dispose();
                stop.Dispose();
                settings.DetachRuntime();
            }
        }
    }
}
