using System.Threading.Channels;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "GuidancePlayback")]
public sealed class PlannedSpeechTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "LinkNavSpeech-" + Guid.NewGuid().ToString("N"));
    public PlannedSpeechTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, recursive: true);
    private string File(string name) { string path = Path.Combine(directory, name + ".wav"); System.IO.File.WriteAllBytes(path, [1]); return path; }
    private static SpeechUtterance CameraCue(int meters) =>
        PlannedSpeechAnnouncer.DistanceUtterance(meters, null, CameraWarningKind.Calibrated);

    private static void PrepareCameras(PlannedSpeechAnnouncer speech, params (int Meters, double Until)[] cues) =>
        speech.PreparationCache.UpdateRequests("test", cues.Select((cue, index) =>
        {
            var utterance = CameraCue(cue.Meters);
            return new SpeechPreparationRequest(utterance.Text, utterance, false, 0, cue.Until, index);
        }).ToArray());

    private sealed record Request(string Text, TaskCompletionSource<string> Result);
    private sealed class Synthesizer : ISpeechSynthesizer
    {
        public Channel<Request> Requests { get; } = Channel.CreateUnbounded<Request>();
        public async Task<string> SynthesizeAsync(string text, CancellationToken token)
        {
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Requests.Writer.WriteAsync(new(text, result), token);
            return await result.Task.WaitAsync(token);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<Request> Next() => Requests.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UncalibratedNoticePlaysExactPreGeneratedSentenceEvenInside200Meters()
    {
        string path = File("uncalibrated");
        var played = new List<string>();
        await using var speech = new PlannedSpeechAnnouncer(new Synthesizer(),
            preGenerated: new Dictionary<string, string> { [PlannedSpeechAnnouncer.UncalibratedText] = path });
        Assert.True(SpeechTestPlayback.TryStart(speech.PreparationCache, PlannedSpeechAnnouncer.UncalibratedText, played.Add));
        Assert.Equal(path, Assert.Single(played));
    }
    [Fact]
    public async Task PlansStartImmediatelyInTriggerOrderAndShareWholeSentenceCache()
    {
        var synth = new Synthesizer();
        var ready = Channel.CreateUnbounded<bool>();
        var played = new List<string>();
        await using var speech = new PlannedSpeechAnnouncer(synth);
        speech.PreparationCache.CacheChanged += () => ready.Writer.TryWrite(true);
        PrepareCameras(speech, (200, 700), (500, 400), (500, 500));
        var first = await synth.Next();
        Assert.Equal("五百米处，有测速照相", first.Text);
        string firstFile = File("500");
        first.Result.SetResult(firstFile);
        await ready.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = await synth.Next();
        Assert.Equal("两百米处，有测速照相", second.Text);
        second.Result.SetResult(File("200"));
        await ready.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(SpeechTestPlayback.TryStart(speech.PreparationCache, CameraCue(500), played.Add));
        Assert.True(SpeechTestPlayback.TryStart(speech.PreparationCache, CameraCue(200), played.Add));
        Assert.Equal(2, played.Count);
        Assert.Equal(firstFile, played[0]);
        Assert.False(synth.Requests.Reader.TryRead(out _));
    }

    [Fact]
    public async Task UnreadyTriggerDoesNotPlayAndCompletionNeverPlaysLate()
    {
        var synth = new Synthesizer();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var played = new List<string>();
        await using var speech = new PlannedSpeechAnnouncer(synth);
        speech.PreparationCache.CacheChanged += () => ready.TrySetResult();
        PrepareCameras(speech, (500, 300));
        var request = await synth.Next();
        Assert.False(SpeechTestPlayback.TryStart(speech.PreparationCache, CameraCue(500), played.Add));
        speech.PreparationCache.ClearPlan("test");
        request.Result.SetResult(File("finished-after-trigger"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Empty(played);
    }

    [Fact]
    public async Task RouteChangesReorderUnstartedJobsAndPauseClearsThem()
    {
        var synth = new Synthesizer();
        var ready = Channel.CreateUnbounded<bool>();
        await using var speech = new PlannedSpeechAnnouncer(synth);
        speech.PreparationCache.CacheChanged += () => ready.Writer.TryWrite(true);
        PrepareCameras(speech, (0, 0), (200, 100), (500, 700));
        var generic = await synth.Next();
        Assert.Equal("有测速照相", generic.Text);
        PrepareCameras(speech, (500, 300));
        generic.Result.SetResult(File("generic"));
        await ready.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var next = await synth.Next();
        Assert.Equal("五百米处，有测速照相", next.Text);
        speech.PreparationCache.ClearPlan("test");
        next.Result.SetResult(File("500"));
        await ready.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(synth.Requests.Reader.TryRead(out _));
    }

    [Fact]
    public async Task StopCancelsNativeRequestWithoutPlaying()
    {
        var synth = new Synthesizer();
        var played = new List<string>();
        var speech = new PlannedSpeechAnnouncer(synth);
        PrepareCameras(speech, (500, 300));
        await synth.Next();
        await speech.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Empty(played);
    }

    [Fact]
    public async Task DeletedReadyFileIsRegeneratedEvenWhenThePlanIsUnchanged()
    {
        var synth = new Synthesizer();
        var ready = Channel.CreateUnbounded<bool>();
        var played = new List<string>();
        await using var speech = new PlannedSpeechAnnouncer(synth);
        speech.PreparationCache.CacheChanged += () => ready.Writer.TryWrite(true);
        PrepareCameras(speech, (500, 300));
        string old = File("old");
        (await synth.Next()).Result.SetResult(old);
        await ready.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        System.IO.File.Delete(old);
        PrepareCameras(speech, (500, 300));
        string replacement = File("regenerated");
        (await synth.Next()).Result.SetResult(replacement);
        await ready.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(SpeechTestPlayback.TryStart(speech.PreparationCache, CameraCue(500), played.Add));
        Assert.Equal(replacement, Assert.Single(played));
    }

    [Theory]
    [InlineData(500, 499, "五百米处，有测速照相。")]
    [InlineData(200, 199, "两百米处，有测速照相。")]
    [InlineData(500, 300, "前方有测速照相。")]
    [InlineData(200, 60, "两百米处，有测速照相。")]
    [InlineData(500, 150, "前方有测速照相。")]
    public void LateRecognitionDoesNotSpeakAnIncorrectFixedDistance(double stage, double actual, string expected)
        => Assert.Equal(expected, PlannedSpeechAnnouncer.Text(stage, actual));

    [Fact]
    public void SpeechSettingsResolvePathsFromHostEvenWithoutBundledAssets()
    {
        Assert.False(SpeechOptions.Load(directory).Enabled);
        Directory.CreateDirectory(Path.Combine(directory, "Settings"));
        System.IO.File.WriteAllText(Path.Combine(directory, "Settings", "LinkEts2Nav.Speech.json"),
            """{"enabled":true,"modelDirectory":"Models/kokoro","voice":"zf_067","threads":2}""");
        var options = SpeechOptions.Load(directory);
        Assert.Equal(Path.Combine(directory, "Models", "kokoro"), options.ModelDirectory);
        Assert.Equal(Path.Combine(directory, "Tools", "LinkEts2Nav.Speech", "LinkEts2Nav.Speech.dll"), options.WorkerPath);
        Assert.StartsWith(directory, options.CacheDirectory);
    }

    [Theory]
    [InlineData(null, true, "SpeechPack")]
    [InlineData("""{"packDirectory":"recordings"}""", true, "recordings")]
    [InlineData("""{"enabled":false}""", false, "SpeechPack")]
    [InlineData("""{"workerPath":"Tools/LinkEts2Nav.Speech-008e84d089f3/LinkEts2Nav.Speech.dll"}""", true, "SpeechPack")]
    [InlineData("""{"workerPath":{"ignored":true},"packDirectory":"recordings"}""", true, "recordings")]
    [InlineData("""{"workerPath":null}""", true, "SpeechPack")]
    [InlineData("""{"workerPath":""}""", true, "SpeechPack")]
    public void BundledSpeechWorksWithFreshAndExistingSettings(string? settings, bool enabled, string pack)
    {
        string model = Directory.CreateDirectory(Path.Combine(directory, "Assets", "LinkEts2Nav", "SpeechModel")).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(model, "model.onnx"), [1]);
        string worker = Directory.CreateDirectory(Path.Combine(directory, "Tools", "LinkEts2Nav.Speech")).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(worker, "LinkEts2Nav.Speech.exe"), [1]);
        System.IO.File.WriteAllBytes(Path.Combine(worker, "LinkEts2Nav.Speech.dll"), [1]);
        if (settings is not null)
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "Settings")).FullName;
            System.IO.File.WriteAllText(Path.Combine(folder, "LinkEts2Nav.Speech.json"), settings);
        }

        var options = SpeechOptions.Load(directory);
        Assert.Equal(enabled, options.Enabled);
        Assert.False(options.PreparedSpeechOnly);
        if (!enabled) return;
        Assert.Equal(model, options.ModelDirectory);
        Assert.Equal(Path.Combine(worker, "LinkEts2Nav.Speech.dll"), options.WorkerPath);
        Assert.Equal(pack == "SpeechPack" ? Path.Combine(directory, "Assets", "LinkEts2Nav", pack) : Path.Combine(directory, pack),
            options.PackDirectory);
    }
}
