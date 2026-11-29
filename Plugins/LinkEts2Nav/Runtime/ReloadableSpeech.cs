using LinkEts2Nav.Core;
using System.Collections.Frozen;

namespace LinkEts2Nav.Runtime;

/// <summary>Swaps only speech resources; map, route progress and trigger consumption remain intact.</summary>
public sealed class ReloadableSpeech:ISpeechPreparationSynthesizer,ISpeechSynthesisDiagnostics
{
    private sealed class Generation(ISpeechSynthesizer worker)
    {
        public ISpeechSynthesizer Worker {get;}=worker;
        public CancellationTokenSource Stop {get;}=new();
        public TaskCompletionSource Drained {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile Task<Generation>? Replacement;
        public Task? Retirement;public int Active;public bool Retiring;
    }
    public bool? LastCacheHit {get{lock(gate)return(worker.Worker as ISpeechSynthesisDiagnostics)?.LastCacheHit;}}
    private readonly SpeechOptions options;
    private readonly SpeechPackSettings settings;
    private readonly Func<SpeechOptions,ISpeechSynthesizer> create;
    private readonly object gate=new();
    private Generation worker;
    private Task<Generation>? transition;
    private bool closed;
    private long revision;
    private IReadOnlySet<string> names;
    private IReadOnlyDictionary<string,string> fixedFiles;
    public IReadOnlySet<string> Names { get { lock(gate) return names; } }
    public IReadOnlyDictionary<string,string> Fixed { get { lock(gate) return fixedFiles; } }
    public ReloadableSpeech(SpeechOptions options,SpeechPackSettings settings,Action<string>? log=null,
        Func<SpeechOptions,ISpeechSynthesizer>? create=null)
    {
        this.options=options;this.settings=settings;this.create=create??(value=>new KokoroSpeechProcess(value));
        var startup=LoadStartup(options.PackDirectory,settings.ResourceCache,log);
        worker=new(this.create(WorkerOptions(startup.Directory)));
        fixedFiles=startup.Fixed;
        names=startup.Names.Keys.ToFrozenSet(StringComparer.Ordinal);
        revision=settings.Pending is {} saved&&Path.GetFullPath(saved.Directory)==Path.GetFullPath(options.PackDirectory)?saved.Revision:0;
        settings.MarkActive(options.PackDirectory);
    }
    private static SpeechPackResources LoadStartup(string directory,string cache,Action<string>? log)
        =>SpeechPackResources.Capture(directory,cache,reportInvalid:(location,error)=>
            log?.Invoke($"预生成语音目录未加载：{location}。{error.Message}"));

    private SpeechOptions WorkerOptions(string directory) => new()
    {
        Enabled=options.Enabled,PreparedSpeechOnly=options.PreparedSpeechOnly,ModelDirectory=options.ModelDirectory,
        WorkerPath=options.WorkerPath,CacheDirectory=options.CacheDirectory,Voice=options.Voice,
        Threads=options.Threads,PackDirectory=directory
    };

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
        Generation selected;Task<Generation>? replacement;
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            selected=worker;replacement=selected.Replacement;
            if(replacement is null)selected.Active++;
        }
        if(replacement is null)
        {
            using var request=CancellationTokenSource.CreateLinkedTokenSource(token,selected.Stop.Token);
            try
            {
                var audio=selected.Worker is ISpeechPreparationSynthesizer service
                    ? await service.PrepareAsync(utterance,request.Token).ConfigureAwait(false)
                    : new(await selected.Worker.SynthesizeAsync(utterance.Text,request.Token).ConfigureAwait(false),
                        utterance.Text,SpeechAudioSource.LocalSynthesis,(selected.Worker as ISpeechSynthesisDiagnostics)?.LastCacheHit);
                request.Token.ThrowIfCancellationRequested();
                return audio;
            }
            catch(OperationCanceledException) when(selected.Stop.IsCancellationRequested&&!token.IsCancellationRequested&&selected.Replacement is not null)
            {replacement=selected.Replacement;}
            finally
            {
                lock(gate)
                    if(--selected.Active==0&&selected.Retiring)selected.Drained.TrySetResult();
            }
        }
        await replacement!.WaitAsync(token).ConfigureAwait(false);
        throw new SpeechResourcesChangedException();
    }

    public async Task<bool> ApplyPendingAsync(SpeechAnnouncementQueue queue)
    {
        while(true)
        {
            Task<Generation> operation;TaskCompletionSource? start=null;
            lock(gate)
            {
                ObjectDisposedException.ThrowIf(closed,this);
                if(transition is {} pending)operation=pending;
                else
                {
                    if(settings.Pending is not {} selection||selection.Revision<=revision)return false;
                    start=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    operation=SwitchAsync(worker,selection,queue,start.Task);
                    worker.Replacement=operation;transition=operation;
                }
            }
            // Publish the replacement task before any old request is canceled.
            start?.SetResult();
            await operation.ConfigureAwait(false);
            lock(gate)if(ReferenceEquals(transition,operation))transition=null;
            if(start is not null)return true;
        }
    }
    private async Task<Generation> SwitchAsync(Generation previous,SpeechPackSelection selection,SpeechAnnouncementQueue queue,Task start)
    {
        await start.ConfigureAwait(false);
        await Retire(previous).ConfigureAwait(false);
        var resources=selection.Resources??throw new InvalidOperationException("Pending speech pack has no validated resource version.");
        var next=new Generation(create(WorkerOptions(resources.Directory)));
        bool installed=false;
        try
        {
            var nextFixed=resources.Fixed;
            var nextNames=resources.Names.Keys.ToFrozenSet(StringComparer.Ordinal);
            queue.ReplacePreparedAudio(nextFixed,()=>
            {
                lock(gate){worker=next;fixedFiles=nextFixed;names=nextNames;installed=true;}
            });
            revision=selection.Revision;settings.MarkActive(selection.Directory);
            return next;
        }
        finally{if(!installed)await Retire(next).ConfigureAwait(false);}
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
        Task<Generation>? pending;
        lock(gate){closed=true;pending=transition;}
        try{if(pending is not null)await pending.ConfigureAwait(false);}
        finally
        {
            Generation current;lock(gate)current=worker;
            try{await Retire(current).ConfigureAwait(false);}
            finally{settings.MarkActive(null);}
        }
    }
}
