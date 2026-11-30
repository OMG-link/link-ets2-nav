using System.Threading.Channels;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

public sealed class SharedSpeechPreparationTests : IDisposable
{
    private readonly string directory=Directory.CreateTempSubdirectory("speech-preparation-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Pending(SpeechUtterance Utterance,TaskCompletionSource<PreparedSpeechAudio> Completion);
    private sealed class Worker : ISpeechPreparationSynthesizer
    {
        public Channel<Pending> Requests { get; }=Channel.CreateUnbounded<Pending>();
        public Task<string> SynthesizeAsync(string text,CancellationToken token)
            => throw new InvalidOperationException("The host must submit the typed utterance.");
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        public async Task<PreparedSpeechAudio> PrepareAsync(SpeechUtterance utterance,CancellationToken token)
        {
            var completion=new TaskCompletionSource<PreparedSpeechAudio>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Requests.Writer.WriteAsync(new(utterance,completion),token);
            return await completion.Task.WaitAsync(token);
        }
        public Task<Pending> Next()=>Requests.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5),Token);
    }
    private sealed class Player : IGuidanceAudioPlayer
    {
        public Channel<string> Heard { get; }=Channel.CreateUnbounded<string>();
        public Task PlayAsync(string file,CancellationToken token)
        {
            Heard.Writer.TryWrite(Path.GetFileNameWithoutExtension(file));
            return Task.CompletedTask;
        }
        public Task<string> Next()=>Heard.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5),Token);
    }
    private string Clip(string name)
    {
        string file=Path.Combine(directory,name+".wav");
        File.WriteAllBytes(file,[1]);
        return file;
    }
    private void Complete(Pending request,string file,string? spoken=null,SpeechAudioSource source=SpeechAudioSource.LocalSynthesis)
        =>request.Completion.SetResult(new(Clip(file),spoken??request.Utterance.Text,source,false));

    [Fact]
    public async Task WaitingExecutionWinsOverWaitingPreviewAndSharedAudioIsPreparedOnce()
    {
        var worker=new Worker();var player=new Player();
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{});
        await using var playback=new GuidancePlaybackManager(queue,player,()=>null);
        queue.UpdateRequests("plan",[new("early",new("already started"),false,20,30,0),
            new("later",new("background"),false,0,100,1)]);
        var early=await worker.Next();Assert.Equal("already started",early.Utterance.Text);
        playback.BeginUpdate();
        playback.ApplyBatch([
            ..GuidanceTestSeries.Due(new("road","preview","preview",0,10,"preview")),
            ..GuidanceTestSeries.Due(new("road","first","execution",0,0,"execute")),
            ..GuidanceTestSeries.Due(new("road","second","other-execution",0,0,"execute"))
        ],true);
        Complete(early,"early");
        var execution=await worker.Next();Assert.Equal("execute",execution.Utterance.Text);
        Complete(execution,"execution");
        var preview=await worker.Next();Assert.Equal("preview",preview.Utterance.Text);
        Complete(preview,"preview");
        Assert.Equal("execution",await player.Next());
        Assert.Equal("execution",await player.Next());
        Assert.Equal("preview",await player.Next());
        Assert.Equal("background",(await worker.Next()).Utterance.Text);
    }

    [Fact]
    public async Task RewordAndWithdrawalCannotUseLateAudioFromPreviousRequestVersions()
    {
        var worker=new Worker();var player=new Player();
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{});
        await using var playback=new GuidancePlaybackManager(queue,player,()=>null);
        playback.ApplyBatch(GuidanceTestSeries.Due(new("camera","event","limit",0,0,"50")),true);
        var old=await worker.Next();
        var current=new SpeechContent(Camera:new("测速限速",null,"八十",80));
        playback.Refresh("camera",[new("limit","event",SpeechTriggerKind.Execution,0,"80"){Content=current}]);
        Complete(old,"old");
        var updated=await worker.Next();
        Assert.Equal(80,updated.Utterance.Content?.Camera?.SpeedLimitKph);
        Assert.False(queue.GetResult("guidance-playback","camera\u001flimit",old.Utterance).Current);
        Assert.False(player.Heard.Reader.TryRead(out _));
        playback.Withdraw("camera",["event"]);
        Complete(updated,"withdrawn");
        playback.Notify("camera",new("replacement","kept"));
        var replacement=await worker.Next();Assert.Equal("kept",replacement.Utterance.Text);
        Complete(replacement,"kept");
        Assert.Equal("kept",await player.Next());
        Assert.False(player.Heard.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ReadyMainClauseCanPlayWhileJoinedAudioIsBeingPreparedAndHelperRemainsIndependent()
    {
        var worker=new Worker();var player=new Player();
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{},preGenerated:new Dictionary<string,string>
            {["main"]=Clip("main"),["helper"]=Clip("helper")});
        await using var playback=new GuidancePlaybackManager(queue,player,()=>null);
        var follow=new SpeechFollowOn("aux","aux","aux-trigger","main");
        playback.ApplyBatch(GuidanceTestSeries.Due(new("route","turn","turn-trigger",0,0,"main then helper"){FollowOn=follow}),true);
        Assert.Equal("main",await player.Next());
        playback.ApplyBatch(GuidanceTestSeries.Due(new("route","aux","aux-trigger",0,1,"helper")),true);
        Assert.Equal("helper",await player.Next());
        Assert.False(player.Heard.Reader.TryRead(out _));
    }

    [Fact]
    public async Task CompletionMetricsUseActualGenericWordingAndExplicitFailureReasons()
    {
        var worker=new Worker();var player=new Player();var usage=new SpeechUsageCollector();
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{},usage:usage);
        await using var playback=new GuidancePlaybackManager(queue,player,()=>"tone.wav",usage:usage);
        var completed=Channel.CreateUnbounded<string>();
        playback.Played+=speech=>completed.Writer.TryWrite(speech.Text);
        playback.Notify("navigation",new("named","named route")
            {Content=new(Names:new("","named"," route","generic route"))});
        Complete(await worker.Next(),"generic","generic route",SpeechAudioSource.RecordedFragments);
        Assert.Equal("generic",await player.Next());
        Assert.Equal("generic route",await completed.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5),Token));
        playback.Notify("navigation",new("missing","missing recording"));
        (await worker.Next()).Completion.SetException(new SpeechUnavailableException(SpeechUnavailableReason.MissingRecording,"missing"));
        Assert.Equal("tone",await player.Next());
        await completed.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5),Token);
        var generic=Assert.Single(usage.Capture().Entries,entry=>entry.Text=="generic route");
        Assert.Equal(1,generic.PlayedCount);Assert.Equal(1,generic.GenericFallbackPlayedCount);
        Assert.Equal(1,generic.RecordedFragmentPlayedCount);Assert.Equal(1,generic.WaitCount);
        Assert.Equal(SpeechUnavailableReason.MissingRecording,playback.RecentPlayback[^1].UnavailableReason);
        Assert.Equal(0,Assert.Single(usage.Capture().Entries,entry=>entry.Text=="named route").PlayedCount);
    }

    [Fact]
    public async Task SavedResourceVersionPinsAllFragmentsAndInvalidCandidateDoesNotReplaceIt()
    {
        string pack=Path.Combine(directory,"pack");
        string journey=Path.Combine(pack,"Journey");
        await SpeechPackBuilder.BuildAsync(journey,"model","voice",["clause"],(_,_)=>Task.FromResult(new byte[]{1,0,2,0}),cancellationToken:Token);
        var settings=new SpeechPackSettings(directory);
        var saved=await settings.SaveAsync(pack,Token);
        var pinned=PreGeneratedSpeech.Load(Path.Combine(saved.Resources!.Directory,"Journey"));
        var original=PreGeneratedSpeech.Load(journey);
        File.WriteAllBytes(original["clause"],[1,2,3]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>settings.SaveAsync(pack,Token));
        Assert.Same(saved,settings.Pending);
        Assert.Equal(new byte[]{1,0,2,0},PcmAudio.Read(pinned["clause"]));
    }

    [Fact]
    public async Task PackPublicationRejectsLateAudioAndDoesNotReopenConsumedTriggers()
    {
        var worker=new Worker();var player=new Player();
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{},preGenerated:new Dictionary<string,string>
            {["first"]=Clip("old-first")});
        await using var playback=new GuidancePlaybackManager(queue,player,()=>null);
        var played=Channel.CreateUnbounded<string>();
        playback.Played+=speech=>played.Writer.TryWrite(speech.TriggerId);
        var first=GuidanceTestSeries.Due(new("route","first-event","first-trigger",0,0,"first"));
        playback.ApplyBatch(first,true);
        Assert.Equal("old-first",await player.Next());
        Assert.Equal("first-trigger",await played.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5),Token));

        playback.ApplyBatch(GuidanceTestSeries.Due(new("route","second-event","second-trigger",0,0,"second")),true);
        var retiring=await worker.Next();
        queue.ReplacePreparedAudio(new Dictionary<string,string>{["first"]=Clip("new-first"),["second"]=Clip("new-second")},()=>{});
        Assert.Equal("new-second",await player.Next());
        Complete(retiring,"old-second");
        Assert.Equal("second-trigger",await played.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5),Token));
        playback.ApplyBatch(first,true);
        Assert.Empty(playback.Pending);
        Assert.False(player.Heard.Reader.TryRead(out _));
    }

    [Fact]
    public async Task PreparedOnlyWorkerReportsNamedAssemblyGenericRecordingAndMissingAudio()
    {
        string pack=Path.Combine(directory,"recordings");
        const string before="即将进入", after="城区，请注意减速慢行。", generic="即将进入城区，请注意减速慢行。";
        await SpeechPackBuilder.BuildAsync(pack,"model","voice",[before,after,generic],
            (_,_)=>Task.FromResult(new byte[]{1,0}),cancellationToken:Token);
        await SpeechPackBuilder.BuildAsync(Path.Combine(pack,"CityNames"),"model","voice",["Oslo"],
            (_,_)=>Task.FromResult(new byte[]{4,0}),cancellationToken:Token);
        await using var worker=new KokoroSpeechProcess(new SpeechOptions
        {
            Enabled=true,PreparedSpeechOnly=true,PackDirectory=pack,
            CacheDirectory=Path.Combine(directory,"audio"),WorkerPath=typeof(SpeechPack).Assembly.Location
        });
        SpeechUtterance Utterance(string name)=>new(before+name+after,new(Names:new NamedSpeech(before,name,after,generic)
            { AllowRecordedFallback = true }));
        var named=await worker.PrepareAsync(Utterance("Oslo"),Token);
        Assert.Equal(Utterance("Oslo").Text,named.SpokenText);
        Assert.Equal(SpeechAudioSource.RecordedFragments,named.Source);
        Assert.Equal(new byte[]{1,0,4,0,1,0},PcmAudio.Read(named.File));
        var fallback=await worker.PrepareAsync(Utterance("No recording"),Token);
        Assert.Equal(generic,fallback.SpokenText);
        Assert.Equal(SpeechAudioSource.RecordedFallback,fallback.Source);
        var absent=await Assert.ThrowsAsync<SpeechUnavailableException>(()=>worker.PrepareAsync(new("没有录音"),Token));
        Assert.Equal(SpeechUnavailableReason.MissingRecording,absent.Reason);
    }

    [Fact]
    public async Task ARecordingCacheWriteFaultDoesNotSelectTheVoiceOrBecomeUnavailable()
    {
        string pack=Path.Combine(directory,"recordings");
        await SpeechPackBuilder.BuildAsync(pack,"model","voice",["提示。"],
            (_,_)=>Task.FromResult(new byte[]{1,0}),cancellationToken:Token);
        string blocked=Path.Combine(directory,"not-a-directory");
        File.WriteAllText(blocked,"occupied");
        var source=new SpeechPack(pack,blocked);
        Assert.ThrowsAny<IOException>(()=>source.Generate("提示。",_=>throw new InvalidOperationException("Local fallback was attempted")));
    }

    public void Dispose()=>Directory.Delete(directory,true);
}
