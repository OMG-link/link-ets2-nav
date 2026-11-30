using System.Text.Json.Nodes;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

public sealed class SpeechSnapshotRecoveryTests : IDisposable
{
    private const string Cue = "左转。";
    private readonly string root = Directory.CreateTempSubdirectory("speech-recovery-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Config => Path.Combine(root, "Settings", "LinkEts2Nav.Speech.json");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedWavIsRebuiltOnReSelectionOrOnRestart(bool restart)
    {
        string source = await Pack("source", 1);
        var settings = new SpeechPackSettings(root);
        var speech = Start(settings, source);
        var queue = new SpeechAnnouncementQueue(speech, _ => { }, preGenerated: speech.Fixed);
        string original = speech.Fixed[Cue];
        var oldDirectory = Path.GetDirectoryName(original)!;
        string saved = File.ReadAllText(Config);
        File.Delete(original);

        if (restart)
        {
            await queue.DisposeAsync();
            var messages = new List<string>();
            await using var recovered = Start(new(root), source, messages.Add);
            AssertRecovered(recovered);
            Assert.Contains(messages, message => message.Contains(Path.GetFileName(original)));
        }
        else
        {
            await using (queue)
            {
                var selection = settings.SelectAsync(source, Token);
                await WaitForPending(settings, selection);
                Assert.True(await speech.ApplyPendingAsync(queue, Token));
                await selection;
                AssertRecovered(speech);
                Assert.True(queue.IsReady(Cue));
            }
        }

        void AssertRecovered(ReloadableSpeech recovered)
        {
            Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(recovered.Fixed[Cue]));
            Assert.NotEqual(original, recovered.Fixed[Cue]);
            Assert.True(Directory.Exists(oldDirectory));
            Assert.True(File.Exists(Path.Combine(oldDirectory, "manifest.json")));
            Assert.NotEqual(saved, File.ReadAllText(Config));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentRepairsValidateTheFullManifestSetAndWaveChecksums(bool missingManifest)
    {
        string source = await Pack("source", 1);
        await Pack(Path.Combine("source", "Journey"), 2);
        var settings = new SpeechPackSettings(root);
        var original = (await settings.SaveAsync(source, Token)).Resources!;
        string originalManifest = Path.Combine(original.Directory, "Journey", "manifest.json");
        string originalAudio = Path.Combine(original.Directory, "Journey", SpeechPack.FileName(Cue));
        if (missingManifest) File.Delete(originalManifest);
        else PcmAudio.Write(originalAudio, [3, 0]); // Structurally valid WAV with the wrong checksum.

        var repairs = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Task.Run(() => SpeechPackResources.Capture(source, settings.ResourceCache, Token).Snapshot, Token)));

        Assert.Equal(!missingManifest, File.Exists(originalManifest));
        Assert.Equal(new byte[] { missingManifest ? (byte)2 : (byte)3, 0 }, PcmAudio.Read(originalAudio));
        Assert.True(File.Exists(original.Fixed[Cue]));
        foreach (var repair in repairs)
        {
            Assert.NotEqual(original.Directory, repair.Directory);
            var verified = SpeechPackResources.Load(settings.ResourceCache, repair.Id!, Token);
            var journey = PreGeneratedSpeech.Load(Path.Combine(verified.Directory, "Journey"));
            Assert.Equal(new byte[] { 2, 0 }, PcmAudio.Read(journey[Cue]));
        }
    }

    [Fact]
    public async Task CanceledSelectionPreservesTheAppliedRecordingAcrossRestart()
    {
        string source = await Pack("source", 1);
        var settings = new SpeechPackSettings(root);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var candidate = new Local();
        int workers = 0;
        var speech = new ReloadableSpeech(new() { PackDirectory = source }, settings, create: _ =>
        {
            if (++workers == 1) return new Local();
            cancel.Cancel();
            return candidate;
        });
        await using (var queue = new SpeechAnnouncementQueue(speech, _ => { }, preGenerated: speech.Fixed))
        {
            string applied = File.ReadAllText(Config);
            await Pack("source", 2);
            var selection = settings.SelectAsync(source, cancel.Token);
            await WaitForPending(settings, selection);
            Assert.False(await speech.ApplyPendingAsync(queue, Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => selection);
            Assert.True(candidate.Disposed);
            Assert.Equal(applied, File.ReadAllText(Config));
            Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(speech.Fixed[Cue]));
            File.Delete(Path.Combine(source, "manifest.json")); // An interrupted source update.
        }

        string spelling = OperatingSystem.IsWindows() ? "SOURCE" : "source";
        SetConfiguredDirectory(Path.Combine(".", spelling) + Path.DirectorySeparatorChar);
        await using var restarted = StartFromConfiguration(new(root));
        Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(restarted.Fixed[Cue]));
    }

    [Fact]
    public async Task ManuallyConfiguredNewPackIsUsedOnBothRestarts()
    {
        string original = await Pack("original", 1);
        string updated = await Pack("updated", 2);
        await using (var speech = Start(new(root), original))
            Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(speech.Fixed[Cue]));
        SetConfiguredDirectory("updated");

        var firstSettings = new SpeechPackSettings(root);
        string appliedFile;
        await using (var firstRestart = StartFromConfiguration(firstSettings))
        {
            appliedFile = firstRestart.Fixed[Cue];
            Assert.Equal(new byte[] { 2, 0 }, PcmAudio.Read(appliedFile));
            Assert.Equal(updated, firstSettings.Read().ActiveDirectory);
        }

        SetConfiguredDirectory(updated + Path.DirectorySeparatorChar);
        File.Delete(Path.Combine(updated, "manifest.json"));
        var secondSettings = new SpeechPackSettings(root);
        await using var secondRestart = StartFromConfiguration(secondSettings);
        Assert.Equal(appliedFile, secondRestart.Fixed[Cue]);
        Assert.Equal(updated, secondSettings.Read().ActiveDirectory);
    }

    [Fact]
    public async Task InvalidConfiguredDirectoryKeepsTheOldRecordForSwitchingBack()
    {
        string original = await Pack("original", 1);
        await using (var speech = Start(new(root), original))
            Assert.True(File.Exists(speech.Fixed[Cue]));
        var originalRecord = JsonNode.Parse(File.ReadAllText(Config))!["appliedPack"]!.DeepClone();
        SetConfiguredDirectory("missing");
        var log = new List<string>();

        var failedSettings = new SpeechPackSettings(root);
        await using (var failed = StartFromConfiguration(failedSettings, log.Add))
        {
            Assert.Empty(failed.Fixed);
            Assert.Null(failedSettings.Read().ActiveDirectory);
        }
        Assert.Contains(log, line => line.Contains(Path.Combine(root, "missing")) && line.Contains("目录不存在"));
        Assert.True(JsonNode.DeepEquals(originalRecord, JsonNode.Parse(File.ReadAllText(Config))!["appliedPack"]));

        File.Delete(Path.Combine(original, "manifest.json"));
        SetConfiguredDirectory("original");
        await using var restored = StartFromConfiguration(new(root));
        Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(restored.Fixed[Cue]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task HotSwitchPinsTheValidatedPackContent(bool damageSnapshot, bool changeSource)
    {
        await Pack("original", 1);
        string updated = await Pack("updated", 2);
        string journey = Path.Combine("updated", "Journey");
        await Pack(journey, 3);
        SetConfiguredDirectory("original");
        var settings = new SpeechPackSettings(root);
        var speech = StartFromConfiguration(settings);
        string oldConfig = File.ReadAllText(Config);
        await using (var queue = new SpeechAnnouncementQueue(speech, _ => { }, preGenerated: speech.Fixed))
        {
            var selection = settings.SelectAsync(updated, Token);
            await WaitForPending(settings, selection);
            var snapshot = settings.Pending!.Resources!;
            string candidateWav = Path.Combine(snapshot.Directory, "Journey", SpeechPack.FileName(Cue));
            if (damageSnapshot) File.Delete(candidateWav);
            if (changeSource) await Pack(journey, 4);

            if (damageSnapshot && changeSource)
            {
                Assert.False(await speech.ApplyPendingAsync(queue, Token));
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => selection);
                Assert.Contains("请重新选择", error.Message);
                Assert.Contains("源包内容自选择后已变化", error.Message);
                Assert.Equal(oldConfig, File.ReadAllText(Config));
                Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(queue.GetResult(new(Cue)).Audio!.File));
            }
            else
            {
                Assert.True(await speech.ApplyPendingAsync(queue, Token));
                await selection;
                var appliedDirectory = Path.GetDirectoryName(speech.Fixed[Cue])!;
                if (damageSnapshot) Assert.NotEqual(snapshot.Directory, appliedDirectory);
                var appliedJourney = PreGeneratedSpeech.Load(Path.Combine(appliedDirectory, "Journey"));
                Assert.Equal(new byte[] { 3, 0 }, PcmAudio.Read(appliedJourney[Cue]));
                Assert.Equal(new byte[] { 2, 0 }, PcmAudio.Read(queue.GetResult(new(Cue)).Audio!.File));
            }
        }
        await using var restarted = StartFromConfiguration(new(root));
        Assert.Equal(new byte[] { damageSnapshot && changeSource ? (byte)1 : (byte)2, 0 }, PcmAudio.Read(restarted.Fixed[Cue]));
    }

    [Fact]
    public async Task ASuccessfulSelectionRestartsWithTheNewRecordingEvenIfItsSourceDisappears()
    {
        string original = await Pack("original", 1);
        string updated = await Pack("updated", 2);
        var settings = new SpeechPackSettings(root);
        var speech = Start(settings, original);
        await using (var queue = new SpeechAnnouncementQueue(speech, _ => { }, preGenerated: speech.Fixed))
        {
            var selection = settings.SelectAsync(updated, Token);
            await WaitForPending(settings, selection);
            Assert.True(await speech.ApplyPendingAsync(queue, Token));
            await selection;
        }
        File.Delete(Path.Combine(updated, "manifest.json"));
        File.Delete(Path.Combine(original, "manifest.json"));
        // Test the same implicit enablement path used by the navigation plugin.
        File.WriteAllText(Path.Combine(root, "worker.dll"), "");
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Config))!;
        document["workerPath"] = "worker.dll";
        File.WriteAllText(Config, document.ToJsonString());
        var options = SpeechOptions.Load(root);
        Assert.True(options.Enabled);
        var restartedSettings = new SpeechPackSettings(root);
        await using var restarted = new ReloadableSpeech(options, restartedSettings, create: _ => new Local());
        Assert.Equal(updated, restartedSettings.Read().ActiveDirectory);
        Assert.Equal(new byte[] { 2, 0 }, PcmAudio.Read(restarted.Fixed[Cue]));
    }

    [Fact]
    public async Task FailedCandidateLeavesTheOldWorkerAndApplicationRecordInUse()
    {
        string source = await Pack("source", 1);
        string updated = await Pack("updated", 2);
        var settings = new SpeechPackSettings(root);
        var originalWorker = new Local();
        int workers = 0;
        var speech = new ReloadableSpeech(new() { PackDirectory = source }, settings, create: _ =>
            ++workers == 1 ? originalWorker : throw new IOException("candidate could not be opened"));
        await using var queue = new SpeechAnnouncementQueue(speech, _ => { }, preGenerated: speech.Fixed);
        string applied = File.ReadAllText(Config);
        var selection = settings.SelectAsync(updated, Token);
        await WaitForPending(settings, selection);
        Assert.False(await speech.ApplyPendingAsync(queue, Token));
        var error = await Assert.ThrowsAsync<IOException>(() => selection);
        Assert.Contains("candidate could not be opened", error.Message);
        Assert.Equal(applied, File.ReadAllText(Config));
        Assert.False(originalWorker.Disposed);
        Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(speech.Fixed[Cue]));
    }

    [Fact]
    public async Task BothCopiesDamagedStartsWithLocalSynthesisOrToneAndPreservesTheRecord()
    {
        string source = await Pack("source", 1);
        await using (var speech = Start(new(root), source)) File.Delete(speech.Fixed[Cue]);
        string sourceWav = Path.Combine(source, SpeechPack.FileName(Cue));
        File.Delete(sourceWav);
        string applied = File.ReadAllText(Config);
        var log = new List<string>();

        await using (var speech = Start(new(root), source, log.Add))
        {
            Assert.Empty(speech.Fixed);
            Assert.Equal("local.wav", await speech.SynthesizeAsync(Cue, Token));
        }
        var preparedOnly = new ReloadableSpeech(new()
        {
            PackDirectory = source, PreparedSpeechOnly = true, WorkerPath = typeof(SpeechPack).Assembly.Location
        }, new(root));
        await using var queue = new SpeechAnnouncementQueue(preparedOnly, _ => { }, cancellationToken: Token, preGenerated: preparedOnly.Fixed);
        var player = new Player();
        await using var playback = new GuidancePlaybackManager(queue, player, () => "tone.wav", cancellationToken: Token);
        playback.Notify("recovery", new("cue", Cue));
        Assert.Equal("tone.wav", await player.Played.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Contains(log, message => message.Contains("无法恢复上次应用的语音快照") && message.Contains(Path.GetFileName(sourceWav)));
        Assert.Contains(log, message => message.Contains("无法从源目录恢复语音包") && message.Contains(source));
        Assert.Equal(applied, File.ReadAllText(Config));
    }

    private ReloadableSpeech Start(SpeechPackSettings settings, string source, Action<string>? log = null)
        => new(new() { PackDirectory = source }, settings, log, _ => new Local());

    private ReloadableSpeech StartFromConfiguration(SpeechPackSettings settings, Action<string>? log = null)
    {
        var options = SpeechOptions.Load(root);
        Assert.True(options.Enabled);
        return new(options, settings, log, _ => new Local());
    }

    private void SetConfiguredDirectory(string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        var document = File.Exists(Config) ? JsonNode.Parse(File.ReadAllText(Config))! : new JsonObject();
        document["packDirectory"] = value;
        document["workerPath"] = typeof(SpeechPack).Assembly.Location;
        File.WriteAllText(Config, document.ToJsonString());
    }

    private async Task<string> Pack(string name, byte sample)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        // Replace files in place to exercise a mutable source with a stable directory and filename.
        string file = SpeechPack.FileName(Cue);
        string audio = Path.Combine(path, file);
        PcmAudio.Write(audio, [sample, 0]);
        byte[] wav = await File.ReadAllBytesAsync(audio, Token);
        await File.WriteAllTextAsync(Path.Combine(path, "manifest.json"), System.Text.Json.JsonSerializer.Serialize(
            new PackManifest(1, "model", "voice", [new(Cue, file, SpeechPack.Hash(wav))])), Token);
        return path;
    }

    private static async Task WaitForPending(SpeechPackSettings settings, Task selection)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (settings.Pending is null)
        {
            if (selection.IsCompleted) await selection;
            await Task.Delay(5, timeout.Token);
        }
    }

    private sealed class Local : ISpeechSynthesizer
    {
        public bool Disposed { get; private set; }
        public Task<string> SynthesizeAsync(string text, CancellationToken token) => Task.FromResult("local.wav");
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Player : IGuidanceAudioPlayer
    {
        public TaskCompletionSource<string> Played { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PlayAsync(string file, CancellationToken token) { Played.TrySetResult(file); return Task.CompletedTask; }
    }

    public void Dispose() => Directory.Delete(root, true);
}
