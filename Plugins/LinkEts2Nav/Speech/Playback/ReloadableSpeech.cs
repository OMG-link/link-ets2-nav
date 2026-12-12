using LinkEts2Nav.Core;
using System.Collections.Frozen;
using System.Collections.Concurrent;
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
        public ConcurrentDictionary<(Type Kind, string Raw), Lazy<bool>> NameAvailability { get; } = new();
        public Task Ready { get; init; } = Task.CompletedTask;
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
    private Task<bool>? transition;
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

    internal bool CanSpeakName(PlaceSpeechValue name, CancellationToken token)
    {
        Generation selected;
        lock (gate)
        {
            if (closed) return false;
            selected = worker;
            selected.Active++;
        }
        try
        {
            return selected.NameAvailability.GetOrAdd((name.GetType(), name.Value), _ => new Lazy<bool>(() =>
            {
                if (selected.Worker is not KokoroSpeechProcess process) return false;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token, selected.Stop.Token);
                try
                {
                    selected.Ready.WaitAsync(request.Token).GetAwaiter().GetResult();
                    return process.CanSpeakNameAsync(name, request.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (selected.Replaced && !token.IsCancellationRequested) { return false; }
                catch (Exception error) when (error is SpeechUnavailableException or IOException)
                {
                    log?.Invoke("Speech name query failed: " + error.Message);
                    return false;
                }
            })).Value;
        }
        finally
        {
            lock (gate)
                if (--selected.Active == 0 && selected.Retiring) selected.Drained.TrySetResult();
        }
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
            await selected.Ready.WaitAsync(request.Token).ConfigureAwait(false);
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

    public async Task<bool> ApplyPendingAsync(SpeechPreparationCache queue, CancellationToken token = default)
    {
        Task<bool> operation;
        TaskCompletionSource? start = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            if (transition is {} pending) operation = pending;
            else
            {
                if (settings.Pending is not {} selection || selection.Revision <= revision) return false;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                operation = transition = SwitchAsync(worker, selection, queue, token, start.Task);
            }
        }
        start?.SetResult();
        try { return await operation.ConfigureAwait(false); }
        finally { lock (gate) if (ReferenceEquals(transition, operation)) transition = null; }
    }

    private async Task<bool> SwitchAsync(Generation previous, SpeechPackSelection selection, SpeechPreparationCache queue,
        CancellationToken token, Task start)
    {
        await start.ConfigureAwait(false);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, selection.Token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Generation? next = null;
        bool installed = false;
        bool preparing = true;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            string id = selection.Resources?.Id ?? throw new InvalidOperationException("Pending speech pack has no validated resource version.");
            var resources = SpeechPackResources.LoadSelection(selection.Directory, settings.ResourceCache, id, cancellation.Token);
            next = new Generation(create(WorkerOptions(resources.Directory))) { Ready = ready.Task };
            var nextNames = resources.Names.Keys.ToFrozenSet(StringComparer.Ordinal);
            preparing = false;
            queue.ReplacePreparedAudio(resources.Fixed, () =>
            {
                lock (gate)
                {
                    preparing = true;
                    if (closed) throw new OperationCanceledException("Navigation stopped; speech pack selection was cancelled.");
                    settings.Commit(selection, resources, cancellation.Token, () =>
                    {
                        previous.Replaced = true;
                        worker = next;
                        fixedFiles = resources.Fixed;
                        names = nextNames;
                        installed = true;
                    });
                }
            });
        }
        catch (Exception error)
        {
            selection.Completion.TrySetResult(error);
            if (installed || !preparing ||
                (!SpeechPackFormat.IsReadFailure(error) && error is not OperationCanceledException)) throw;
            log?.Invoke($"Could not switch to speech pack {selection.Directory}: {error.Message}");
            return false;
        }
        finally
        {
            lock (gate) revision = selection.Revision;
            if (installed)
            {
                try { await Retire(previous).ConfigureAwait(false); }
                finally { ready.TrySetResult(); }
            }
            else if (next is not null) await Retire(next).ConfigureAwait(false);
        }
        queue.ThrowIfFaulted();
        return true;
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
        Task<bool>? pending;
        lock(gate){closed=true;pending=transition;}
        try{if(pending is not null)await pending.ConfigureAwait(false);}
        finally
        {
            Generation current;lock(gate)current=worker;
            try{await Retire(current).ConfigureAwait(false);}
            finally{settings.DetachRuntime();}
        }
    }
}
