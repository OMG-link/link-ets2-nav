using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Probe;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "ReplayNavigation")]
[Trait("Interface", "RuntimeSpeechPlayback")]
public sealed class RouteAuditPlaybackTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly GameDataSnapshot Frame = new(new(0,0,0,0,12,1000,true,false,1,Now),
        RouteSnapshot.Parse([], Now), RouteAvailability.None, "session", true);

    private static SpeechSequence Sequence(string id, string text, double at, int priority)
        => new(id, new RouteSpeechEnd(at + 150), [new(id, at, text)],
            [new(id + ":execute", id, SpeechTriggerKind.Execution, at, text) { Priority = priority }]);

    [Fact]
    public async Task ExactMatchesKeepWholeAndComposedProvenanceInTheHostAndReplay()
    {
        string root = Directory.CreateTempSubdirectory("speech-composed-replay-").FullName;
        var token = TestContext.Current.CancellationToken;
        try
        {
            const string whole = "左转。", composed = "五百米后，右转。";
            string pack = Path.Combine(root, "pack");
            var manifest = await SpeechPackBuilder.BuildAsync(pack, "model", "voice", [whole, composed],
                (_, _) => Task.FromResult(new byte[] { 1, 0 }), cancellationToken: token);
            File.WriteAllText(Path.Combine(pack, "manifest.json"), JsonSerializer.Serialize(manifest with
            {
                Entries = manifest.Entries.Select(entry => entry with { Composed = entry.Text == composed }).ToArray()
            }));
            var options = new SpeechOptions
            {
                PackDirectory = pack, WorkerPath = typeof(SpeechPack).Assembly.Location,
                CacheDirectory = Path.Combine(root, "audio"), PreparedSpeechOnly = true, Enabled = true
            };
            var resources = new ReloadableSpeech(options, new SpeechPackSettings(root));
            var stats = new SpeechUsageCollector();
            await using var queue = new SpeechAnnouncementQueue(resources, _ => {}, preGenerated: resources.Fixed, usage: stats);
            await using var playback = new GuidancePlaybackManager(queue, new SilentPlayer(), () => null, usage: stats);
            var results = System.Threading.Channels.Channel.CreateUnbounded<GuidancePlaybackReceipt>();
            playback.PlaybackCompleted += (_, receipt) => results.Writer.TryWrite(receipt);
            foreach (string text in new[] { whole, composed })
            {
                playback.Notify("test", new(text, text));
                var result = await results.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Equal(text == whole ? SpeechAudioSource.Recording : SpeechAudioSource.RecordedFragments, result.AudioSource);
            }
            Assert.Equal(1, Assert.Single(stats.Capture().Entries, entry => entry.Text == whole).ExactPackPlayedCount);
            var scored = Assert.Single(stats.Capture().Entries, entry => entry.Text == composed);
            Assert.Equal(1, scored.RecordedFragmentPlayedCount);
            Assert.Equal(0, scored.ExactPackPlayedCount);

            await using var worker = new KokoroSpeechProcess(options);
            Assert.Equal(SpeechAudioSource.RecordedFragments, (await worker.PrepareAsync(new(composed), token)).Source);
            string routes = Path.Combine(root, "routes.json"), output = Path.Combine(root, "report.json");
            var cues = Enumerable.Repeat(composed, 38).Prepend(whole).Select(text => new { text, content = (SpeechContent?)null, triggerId = text });
            File.WriteAllText(routes, JsonSerializer.Serialize(new
            {
                seed = 0,
                speechRoutes = new object[]
                {
                    new { attempt = 1, played = cues.Take(1) },
                    new { attempt = 2, replayStatus = "completed", played = cues.Skip(1) },
                    new { attempt = 3, replayStatus = "failed", played = cues }
                }
            }));
            Assert.Equal(0, V1SpeechReplay.Run(["--replay-speech-v1", "--routes", routes, "--output", output,
                "--pack-dir", pack, "--cache-dir", options.CacheDirectory, "--prepared-only"]));
            using var replay = JsonDocument.Parse(File.ReadAllText(output));
            var counts = replay.RootElement.GetProperty("counts");
            Assert.Equal(1, counts.GetProperty("recording").GetInt32());
            Assert.Equal(38, counts.GetProperty("assembly").GetInt32());
            Assert.Equal(0, counts.GetProperty("tts").GetInt32());
            Assert.Equal(0d, replay.RootElement.GetProperty("ratios").GetProperty("tts").GetDouble());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class SilentPlayer : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file, CancellationToken token) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordsBothIndependentActionsInPlaybackOrder(bool helperFirst)
    {
        var offered = new List<string>();
        var played = new List<QueuedGuidanceSpeech>();
        using var audit = new AuditSpeechPlayback(played.Add);
        audit.Guidance.Queued += cue => offered.Add(cue.Text);
        var first = Sequence("first", "turn then straight", 0, helperFirst ? 10 : 0);
        var helper = Sequence("helper", "straight", 0, helperFirst ? 0 : 10);
        var future = Sequence("future", "later", 800, 5);
        audit.Guidance.Publish(new("route","session","revision",0,true,Now,[first,helper,future]));
        audit.Guidance.Tick(Frame, Now);
        audit.FinishBatch();

        Assert.Contains(first.Triggers[0].Text, offered);
        Assert.Contains(helper.Triggers[0].Text, offered);
        Assert.Equal(helperFirst ? ["straight", "turn then straight"] : new[] {"turn then straight", "straight"}, played.Select(p => p.Text));
        Assert.All(played, p => Assert.Equal("Execution", p.Stage));
        Assert.DoesNotContain(played, p => p.EventId == "future");
    }

    [Fact]
    public async Task PlaybackReceiptsKeepOriginalFragmentsAndTheActualFallback()
    {
        string root = Directory.CreateTempSubdirectory("speech-audit-receipts-").FullName;
        try
        {
            const string generic = "即将进入城区，请注意减速慢行。";
            static SpeechUtterance City(string name) =>
                new("即将进入" + name + "城区，请注意减速慢行。", new(Names: new NamedSpeech(
                    "即将进入", name, "城区，请注意减速慢行。", generic) { AllowRecordedFallback = true }));
            var recorded = City("Oslo");
            var missing = City("Bergen");
            var contextKeys = SpeechFragmentPlan.Resolve(recorded).Select(part => part.Key);
            var token = TestContext.Current.CancellationToken;
            await SpeechPackBuilder.BuildAsync(root, "model", "voice", [generic], (_, _) => Task.FromResult(new byte[] { 1, 0 }),
                cancellationToken: token);
            await SpeechPackBuilder.BuildAsync(Path.Combine(root, "Navigation"), "model", "voice", contextKeys,
                (_, _) => Task.FromResult(new byte[] { 2, 0 }), cancellationToken: token);
            var synth = new KokoroSpeechProcess(new()
            {
                Enabled = true, PreparedSpeechOnly = true, PackDirectory = root, CacheDirectory = Path.Combine(root, "cache"),
                WorkerPath = typeof(SpeechPack).Assembly.Location
            });
            var played = new List<GuidancePlaybackReceipt>();
            using (var audit = new AuditSpeechPlayback((_, receipt) => played.Add(receipt), synth))
            {
                foreach (var (id, utterance) in new[] { ("assembled", recorded), ("generic", missing) })
                {
                    audit.Guidance.Notify("city", Frame.SessionId, new(id, utterance.Text) { Content = utterance.Content });
                    audit.FinishBatch();
                }
            }
            Assert.Collection(played,
                receipt =>
                {
                    Assert.Equal(recorded, receipt.Original);
                    Assert.Equal("Oslo", Assert.Single(SpeechFragmentPlan.Resolve(receipt.Original), p => p.Text == "Oslo").Text);
                    Assert.Equal(recorded.Text, receipt.SpokenText);
                    Assert.Equal(SpeechAudioSource.RecordedFragments, receipt.AudioSource);
                },
                receipt =>
                {
                    Assert.Equal(missing, receipt.Original);
                    Assert.Equal("Bergen", receipt.Original.Content!.Names!.First);
                    Assert.Equal(generic, receipt.SpokenText);
                    Assert.Equal(SpeechAudioSource.RecordedFallback, receipt.AudioSource);
                });

            string routes = Path.Combine(root, "routes.json");
            string output = Path.Combine(root, "replay.json");
            await File.WriteAllTextAsync(routes, JsonSerializer.Serialize(new
            {
                seed = 5,
                speechRoutes = new[] { new { attempt = 1, played = played.Select(receipt => new
                    { text = receipt.Original.Text, content = receipt.Original.Content, triggerId = receipt.TriggerId }) } }
            }), token);
            Assert.Equal(0, V1SpeechReplay.Run(["--replay-speech-v1", "--routes", routes, "--output", output,
                "--pack-dir", root, "--cache-dir", Path.Combine(root, "cache"), "--prepared-only"]));
            using var replay = JsonDocument.Parse(File.ReadAllText(output));
            Assert.Equal(1, replay.RootElement.GetProperty("counts").GetProperty("assembly").GetInt32());
            Assert.Equal(1, replay.RootElement.GetProperty("counts").GetProperty("failure").GetInt32());
            var replayFailure = replay.RootElement.GetProperty("played")[1];
            Assert.False(replayFailure.GetProperty("playable").GetBoolean());
            Assert.Equal("MissingRecording", replayFailure.GetProperty("failureReason").GetString());
            Assert.Equal(missing.Text, replayFailure.GetProperty("original").GetProperty("Text").GetString());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CompletedReplanKeepsItsJourneyFragmentsAndNormalPrefixTrimmingIsSilent()
    {
        var played = new List<GuidancePlaybackReceipt>();
        using var audit = new AuditSpeechPlayback((_, receipt) => played.Add(receipt));
        audit.Guidance.JourneyEstimateProvider = _ => new(2100, 61, null);
        var state = NavigationRouteState.Empty;
        void Tick(int seconds, params ulong[] nodes)
        {
            var at = Now.AddSeconds(seconds);
            var route = RouteSnapshot.Parse(nodes.Select((uid, index) => new RouteNode(uid, (nodes.Length - index - 1) * 800, 0)), at);
            state = state.Accept(route);
            var frame = Frame with { Route = route, RouteAvailability = route.Availability, NavigationRoute = state,
                Vehicle = Frame.Vehicle! with { X = seconds * 12, ReceivedAt = at } };
            audit.Guidance.Observe(frame, at);
            audit.Guidance.Tick(frame, at);
            audit.FinishBatch();
        }
        Tick(0, 1, 2, 3, 4);
        Tick(1, 2, 3, 4);
        Assert.Single(played);
        Tick(2, 2, 3, 5, 6);
        Tick(3, 3, 5, 6);
        Assert.Equal(2, played.Count);
        var replan = played[1];
        Assert.StartsWith("重新规划路线，", replan.Original.Text);
        Assert.Equal(replan.Original.Text, replan.SpokenText);
        Assert.Equal(2, SpeechFragmentPlan.Resolve(replan.Original).Count(part => !part.Fixed));
    }
}
