using System.Threading.Channels;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "SpeechToolProtocol")]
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedAudioCanStartAfterAnUnlocatedOrPausedFrame(bool paused)
    {
        var worker = new Worker();
        var player = new Player();
        await using var queue = new SpeechAnnouncementQueue(worker,_=>{});
        await using var playback = new GuidancePlaybackManager(queue,player,()=>null);
        var guidance = new GuidanceCoordinator(queue,playback);
        var trigger = TurnTrigger(false);
        guidance.Publish(TurnPlan(trigger,10));
        guidance.Tick(Frame,SampleTime);
        var request = await worker.Next();

        var bad = paused ? Frame with {Vehicle=Frame.Vehicle! with {Paused=true}} : Frame;
        if(!paused) guidance.Suspend("navigation");
        guidance.Tick(bad,SampleTime);
        Assert.Equal(trigger.Id,Assert.Single(playback.Pending).TriggerId);
        Assert.Empty(guidance.LatestTriggers);
        Complete(request,"ready-during-gap");
        Assert.Equal("ready-during-gap",await player.Next());

        guidance.Publish(TurnPlan(trigger,31));
        guidance.Tick(Frame,SampleTime);
        Assert.Contains(guidance.LatestTriggers,r=>r.Disposition==TriggerDisposition.Ended);
        Assert.Empty(playback.Pending);
    }

    [Fact]
    public async Task LateAudioFromBeforeTheReplanCannotSatisfyTheReusedTriggerId()
    {
        var worker=new Worker();
        var player=new Player();
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{});
        await using var playback=new GuidancePlaybackManager(queue,player,()=>null);
        var guidance=new GuidanceCoordinator(queue,playback);
        var point=TurnTrigger(false);
        void Publish(ulong goal,SpeechTrigger trigger)
        {
            var frame=Frame with {Route=RouteSnapshot.Parse([new(1,1000,50),new(goal,0,0)],SampleTime),
                RouteAvailability=RouteAvailability.Available};
            guidance.BeginFrame();
            guidance.Observe(frame,SampleTime,processJourney:false);
            guidance.Publish(TurnPlan(trigger,10) with {RouteRevision=frame.Route.Revision});
            guidance.Tick(frame,SampleTime);
        }

        Publish(2,point);
        var old=await worker.Next();
        var newPoint=point with {Text="new route turn",Content=null};
        Publish(3,newPoint);
        Assert.Equal(newPoint.Text,Assert.Single(playback.Pending).Text);
        Complete(old,"old");
        var current=await worker.Next();
        Assert.Equal(newPoint.Text,current.Utterance.Text);
        Assert.False(player.Heard.Reader.TryRead(out _));
        Complete(current,"new");
        Assert.Equal("new",await player.Next());
    }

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

    private const string Turn = "左转。";
    private const string TurnThenDestination = "左转，然后到达目的地。";
    private static readonly DateTimeOffset SampleTime = DateTimeOffset.UnixEpoch;
    private static readonly GameDataSnapshot Frame = new(new(0,0,0,0,12,1000,true,false,1,SampleTime),
        RouteSnapshot.Parse([], SampleTime), RouteAvailability.None, "session", true);
    private static SpeechTrigger TurnTrigger(bool combined)
    {
        NavigationManeuver[] actions=[new("turn",ManeuverKind.TurnLeft,100,"a","b")
            {JunctionId="turn",EndDistanceMeters=108}];
        if(combined)actions=[..actions,new("destination",ManeuverKind.Destination,116,"b","c")
            {JunctionId="destination",EndDistanceMeters=146}];
        var plan=new NavigationEventPlanner().Build("session","route",SampleTime,0,actions,true,false,false,new());
        var cue=Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&t.Id.StartsWith("turn@",StringComparison.Ordinal));
        Assert.Equal(combined?TurnThenDestination:Turn,cue.Text);
        return cue with{Id="execute",EventId="turn",AlongMeters=10,Window=null,Priority=0};
    }
    private static GuidanceSourcePlan TurnPlan(SpeechTrigger trigger,double along) => new("navigation","session","route",along,true,SampleTime,
        [new("turn",new RouteSpeechEnd(30),[new("turn",15,"turn")],[trigger])]);

    [Theory]
    [InlineData(false,"ready")]
    [InlineData(true,"ready")]
    [InlineData(false,"expired")]
    [InlineData(true,"expired")]
    [InlineData(false,"withdrawn")]
    [InlineData(true,"withdrawn")]
    [InlineData(false,"reworded")]
    [InlineData(true,"reworded")]
    [InlineData(false,"unavailable")]
    [InlineData(true,"unavailable")]
    public async Task OrdinaryAndCombinedActionsUseTheSameWaitingAndPlaybackRules(bool combined,string outcome)
    {
        var worker=new Worker();var player=new Player();
        var recordings=new Dictionary<string,string>{["waiting marker"]=Clip("waiting-marker")};
        if(combined)recordings[Turn]=Clip("cached-first-clause");
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{},preGenerated:recordings);
        await using var playback=new GuidancePlaybackManager(queue,player,()=>"tone.wav");
        var guidance=new GuidanceCoordinator(queue,playback);
        var trigger=TurnTrigger(combined);
        string text=trigger.Text;
        void Tick(double along)
        {
            guidance.Publish(TurnPlan(trigger,along));
            guidance.Tick(Frame,SampleTime);
        }
        Tick(0);
        var request=await worker.Next();
        Assert.Equal(text,request.Utterance.Text);
        Tick(10);
        playback.Notify("test",new("waiting","waiting marker"){Priority=10});
        Assert.Equal("waiting-marker",await player.Next());
        Assert.Equal(text,Assert.Single(playback.Pending).Text);

        const string revisedText="请在路口左转。";
        if(outcome=="expired")Tick(31);
        else if(outcome=="withdrawn")playback.Withdraw("navigation",["turn"]);
        else if(outcome=="reworded")
        {
            guidance.Publish(TurnPlan(trigger with{Text=revisedText},10));
            guidance.Tick(Frame,SampleTime);
        }
        if(outcome=="unavailable")request.Completion.SetException(
            new SpeechUnavailableException(SpeechUnavailableReason.MissingRecording,"test recording unavailable"));
        else Complete(request,"current-action");

        if(outcome=="reworded")
        {
            var revised=await worker.Next();
            Assert.Equal(revisedText,revised.Utterance.Text);
            Complete(revised,"revised-action");
        }

        // The worker can only start this request after the action's result was published.
        playback.Notify("test",new("finished","finished marker"){Priority=10});
        var marker=await worker.Next();
        Assert.Equal("finished marker",marker.Utterance.Text);
        Complete(marker,"finished-marker");
        if(outcome=="ready")Assert.Equal("current-action",await player.Next());
        else if(outcome=="reworded")Assert.Equal("revised-action",await player.Next());
        else if(outcome=="unavailable")Assert.Equal("tone",await player.Next());
        Assert.Equal("finished-marker",await player.Next());
        var receipts=playback.RecentPlayback.Where(receipt=>receipt.TriggerId=="execute").ToArray();
        if(outcome=="ready")
        {
            var receipt=Assert.Single(receipts);
            Assert.Equal(new SpeechUtterance(text,trigger.Content),receipt.Original);
            Assert.Equal(text,receipt.SpokenText);
        }
        else if(outcome=="reworded")Assert.Equal(revisedText,Assert.Single(receipts).SpokenText);
        else if(outcome=="unavailable")Assert.Equal(SpeechUnavailableReason.MissingRecording,Assert.Single(receipts).UnavailableReason);
        else Assert.Empty(receipts);
        Assert.False(player.Heard.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AnalysisOnlyReportsTheCombinationOnceTheFullWordingIsReady()
    {
        var worker=new Worker();
        await using var queue=new SpeechAnnouncementQueue(worker,_=>{},preGenerated:new Dictionary<string,string>
            {[Turn]=Clip("cached-first-clause")});
        var guidance=GuidanceCoordinator.ForAnalysis(queue);
        var queued=new List<string>();
        guidance.Queued+=speech=>queued.Add(speech.Text);
        guidance.Publish(TurnPlan(TurnTrigger(true),10));
        guidance.Tick(Frame,SampleTime);
        var request=await worker.Next();
        Assert.Equal(TurnThenDestination,request.Utterance.Text);
        Assert.Empty(queued);

        Complete(request,"full-action");
        queue.UpdatePlan("test-marker",["after full action"],10);
        Assert.Equal("after full action",(await worker.Next()).Utterance.Text);
        guidance.Tick(Frame,SampleTime);
        guidance.Tick(Frame,SampleTime);
        Assert.Equal(TurnThenDestination,Assert.Single(queued));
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
