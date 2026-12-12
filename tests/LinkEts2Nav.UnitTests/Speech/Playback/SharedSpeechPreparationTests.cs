using System.Threading.Channels;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

public sealed partial class SharedSpeechPreparationTests : IDisposable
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
        public Func<string, CancellationToken, Task>? Finish { get; init; }
        public Task PlayAsync(string file,CancellationToken token)
        {
            Heard.Writer.TryWrite(Path.GetFileNameWithoutExtension(file));
            return Finish?.Invoke(file,token) ?? Task.CompletedTask;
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

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task PublishingUpdatedGuidanceKeepsUnchangedPreparationRequestsLive()
    {
        var worker=new Worker();
        await using var queue=new SpeechPreparationCache(worker,_=>{},cancellationToken:Token);
        var guidance=new GuidanceCoordinator(queue);
        var retained=TurnTrigger(false) with{Id="retained",AlongMeters=80};
        var old=retained with{Id="changed",Text="old cue",Content=null,AlongMeters=100,SequenceOrder=1};
        var removed=old with{Id="removed",Text="removed cue",SequenceOrder=2};
        var plan=TurnPlan(TurnTrigger(false),0);
        var original=Assert.Single(plan.Sequences);
        GuidanceSourcePlan With(params SpeechTrigger[] points)=>plan with
            {Sequences=[new(original.Id,new RouteSpeechEnd(150),original.Events,points)]};
        guidance.Publish(With(retained,old,removed));
        const string channel=GuidanceCoordinator.PreparationChannel;
        string Id(SpeechTrigger point)=>GuidanceCoordinator.PreparationId("navigation",point.Id);
        SpeechUtterance Wording(SpeechTrigger point)=>new(point.Text,point.Content);
        queue.UpdateRequests(channel,new[]{retained,old,removed}.Select((point,index)=>
            new SpeechPreparationRequest(Id(point),Wording(point),false,0,point.AlongMeters,index)).ToArray());
        var request=await worker.Next();
        Assert.Equal(Wording(retained),request.Utterance);
        guidance.Publish(With(retained,old with{Text="new cue"}));
        Assert.True(queue.GetResult(channel,Id(retained),Wording(retained)).Current);
        Assert.False(queue.GetResult(channel,Id(old),Wording(old)).Current);
        Assert.False(queue.GetResult(channel,Id(removed),Wording(removed)).Current);
        Complete(request,"retained");
    }

    [Trait("Group", "GuidancePlayback")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedAudioCanStartAfterAnUnlocatedOrPausedFrame(bool paused)
    {
        var worker = new Worker();
        var player = new Player();
        await using var queue = new SpeechPreparationCache(worker,_=>{});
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

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task LateAudioFromBeforeTheReplanCannotSatisfyTheReusedTriggerId()
    {
        var worker=new Worker();
        var player=new Player();
        await using var queue=new SpeechPreparationCache(worker,_=>{});
        await using var playback=new GuidancePlaybackManager(queue,player,()=>null);
        var guidance=new GuidanceCoordinator(queue,playback);
        var point=TurnTrigger(false);
        void Publish(ulong goal,SpeechTrigger trigger)
        {
            var frame=Frame with {Route=RouteSnapshot.Parse([new(1,1000,50),new(goal,0,0)],SampleTime),
                RouteAvailability=RouteAvailability.Available};
            guidance.BeginFrame();
            guidance.Observe(frame,SampleTime,processJourney:false);
            guidance.Publish(TurnPlan(trigger,10));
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

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task WaitingExecutionWinsOverWaitingPreviewAndSharedAudioIsPreparedOnce()
    {
        var worker=new Worker();var player=new Player();
        await using var queue=new SpeechPreparationCache(worker,_=>{});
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

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task RewordAndWithdrawalCannotUseLateAudioFromPreviousRequestVersions()
    {
        var worker=new Worker();var player=new Player();
        await using var queue=new SpeechPreparationCache(worker,_=>{});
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

    private const string Turn = "左转";
    private const string TurnThenDestination = "左转，然后到达目的地附近，导航结束";
    private static readonly DateTimeOffset SampleTime = DateTimeOffset.UnixEpoch;
    private static readonly GameDataSnapshot Frame = new(new(0,0,0,0,12,1000,true,false,1,SampleTime),
        RouteSnapshot.Parse([], SampleTime), RouteAvailability.None, "session", true);
    private static SpeechTrigger TurnTrigger(bool combined)
    {
        NavigationManeuver[] actions=[new("turn",ManeuverKind.TurnLeft,100,"a","b")
            {JunctionId="turn",EndDistanceMeters=108}];
        if(combined)actions=[..actions,new("destination",ManeuverKind.Destination,116,"b","c")
            {JunctionId="destination",EndDistanceMeters=146}];
        var plan=new NavigationEventPlanner().Build("session",SampleTime,0,actions,true,false,false,new());
        var cue=Assert.Single(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&t.Id.StartsWith("turn@",StringComparison.Ordinal));
        Assert.Equal(combined?TurnThenDestination:Turn,cue.Text);
        return cue with{Id="execute",EventId="turn",AlongMeters=10,Window=null,Priority=0};
    }
    private static GuidanceSourcePlan TurnPlan(SpeechTrigger trigger,double along) => new("navigation","session",along,true,SampleTime,
        [new("turn",new RouteSpeechEnd(30),[new("turn",15,"turn")],[trigger])]);

    [Trait("Group", "GuidancePlayback")]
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
        await using var queue=new SpeechPreparationCache(worker,_=>{},preGenerated:recordings);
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

        const string revisedText="请在路口左转";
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

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task AnalysisOnlyReportsTheCombinationOnceTheFullWordingIsReady()
    {
        var worker=new Worker();
        await using var queue=new SpeechPreparationCache(worker,_=>{},preGenerated:new Dictionary<string,string>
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

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task CompletionMetricsUseActualGenericWordingAndExplicitFailureReasons()
    {
        var worker=new Worker();var player=new Player();var usage=new SpeechUsageCollector();
        await using var queue=new SpeechPreparationCache(worker,_=>{},usage:usage);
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

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task PackPublicationRejectsLateAudioAndDoesNotReopenConsumedTriggers()
    {
        var worker=new Worker();var player=new Player();
        await using var queue=new SpeechPreparationCache(worker,_=>{},preGenerated:new Dictionary<string,string>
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
        long oldVersion = queue.ResourceVersion;
        var oldAudio = queue.GetResult(new SpeechUtterance("first"));
        queue.ReplacePreparedAudio(new Dictionary<string,string>{["first"]=Clip("new-first"),["second"]=Clip("new-second")},()=>{});
        var newAudio = queue.GetResult(new SpeechUtterance("second"));
        Assert.Null(queue.StartPlayback(oldVersion, newAudio, () => throw new InvalidOperationException("Old wording started.")));
        Assert.Null(queue.StartPlayback(queue.ResourceVersion, oldAudio, () => throw new InvalidOperationException("Old audio started.")));
        Assert.False(player.Heard.Reader.TryRead(out _));
        Complete(retiring,"old-second");
        playback.RefreshResources(cue => cue);
        Assert.Equal("new-second",await player.Next());
        Assert.Equal("second-trigger",await played.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5),Token));
        playback.ApplyBatch(first,true);
        Assert.Empty(playback.Pending);
        Assert.False(player.Heard.Reader.TryRead(out _));
    }

    [Trait("Group", "GuidancePlayback")]
    [Fact]
    public async Task AStartedCueFinishesWhileTheWaitingCueIsRewordedForTheNewResources()
    {
        var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string underway = Clip("underway");
        var player = new Player { Finish = (file, token) => file == underway ? playing.Task.WaitAsync(token) : Task.CompletedTask };
        var worker = new Worker();
        await using var queue = new SpeechPreparationCache(worker, _ => {}, preGenerated:
            new Dictionary<string, string> { ["first"] = underway });
        await using var playback = new GuidancePlaybackManager(queue, player, () => null);
        playback.ApplyBatch(GuidanceTestSeries.Due(new("route", "first-event", "first-trigger", 0, 0, "first")), true);
        Assert.Equal("underway", await player.Next());
        var generic = PlaceNameSpeech.City(null, null, "Paris");
        var named = PlaceNameSpeech.Refresh(generic, _ => true);
        playback.ApplyBatch(GuidanceTestSeries.Due(new("city-entry", "second-event", "second-trigger", 0, 0, generic.Text)
            { Content = generic.Content }), true);
        var stale = await worker.Next();

        queue.ReplacePreparedAudio(new Dictionary<string, string> { [generic.Text] = Clip("wrong-version"), [named.Text] = Clip("named") }, () => {});
        Complete(stale, "late");
        playback.RefreshResources(cue => PlaceNameSpeech.Refresh(cue, _ => true));
        Assert.Equal(named.Text, Assert.Single(playback.Pending).Text);
        Assert.Empty(playback.RecentPlayback);
        Assert.False(player.Heard.Reader.TryRead(out _));
        playing.SetResult();
        Assert.Equal("named", await player.Next());
        Assert.True(Assert.Single(playback.RecentPlayback, receipt => receipt.TriggerId == "first-trigger").Completed);
    }

    public void Dispose()=>Directory.Delete(directory,true);
}
