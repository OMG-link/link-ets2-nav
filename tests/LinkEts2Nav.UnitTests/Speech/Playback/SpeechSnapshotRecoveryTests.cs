using System.Text.Json.Nodes;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "GuidancePlayback")]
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
        var queue = new SpeechPreparationCache(speech, _ => { }, preGenerated: speech.Fixed);
        string original = speech.Fixed[Cue];
        var oldDirectory = Path.GetDirectoryName(original)!;
        string saved = File.ReadAllText(Config);
        File.Delete(original);

        if (!restart)
        {
            await settings.SaveAsync(source, Token);
            Assert.Equal(original, speech.Fixed[Cue]);
        }
        await queue.DisposeAsync();
        var messages = new List<string>();
        await using var recovered = Start(new(root), source, messages.Add);
        AssertRecovered(recovered);
        if (restart) Assert.Contains(messages, message => message.Contains(Path.GetFileName(original)));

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
        await using (var speech = Start(settings, source))
        {
            string applied = File.ReadAllText(Config);
            await Pack("source", 2);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settings.SaveAsync(source, cancel.Token));
            Assert.Equal(applied, File.ReadAllText(Config));
            Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(speech.Fixed[Cue]));
            File.Delete(Path.Combine(source, "manifest.json"));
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
        Assert.Contains(log, line => line.Contains(Path.Combine(root, "missing")) && line.Contains("directory does not exist"));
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
    public async Task RestartUsesTheValidatedSelection(bool damageSnapshot, bool changeSource)
    {
        string source = await Pack("source", 1);
        var settings = new SpeechPackSettings(root);
        var log = new List<string>();
        await using (var active = Start(settings, source))
        {
            await Pack("source", 2);
            string journey = Path.Combine("source", "Journey");
            await Pack(journey, 3);
            var snapshot = (await settings.SaveAsync(source, Token)).Resources!;
            if (damageSnapshot) File.Delete(Path.Combine(snapshot.Directory, "Journey", SpeechPack.FileName(Cue)));
            if (changeSource) await Pack(journey, 4);
            Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(active.Fixed[Cue]));
        }
        await using var restarted = StartFromConfiguration(new(root), log.Add);
        Assert.Equal(new byte[] { damageSnapshot && changeSource ? (byte)1 : (byte)2, 0 }, PcmAudio.Read(restarted.Fixed[Cue]));
        if (damageSnapshot && changeSource)
            Assert.Contains(log, message => message.Contains("source speech pack changed after selection"));
        else
        {
            var journey = PreGeneratedSpeech.Load(Path.Combine(Path.GetDirectoryName(restarted.Fixed[Cue])!, "Journey"));
            Assert.Equal(new byte[] { 3, 0 }, PcmAudio.Read(journey[Cue]));
        }
    }

    [Fact]
    public async Task ASuccessfulSelectionRestartsWithTheNewRecordingEvenIfItsSourceDisappears()
    {
        string original = await Pack("original", 1);
        string updated = await Pack("updated", 2);
        var settings = new SpeechPackSettings(root);
        var speech = Start(settings, original);
        await using (var queue = new SpeechPreparationCache(speech, _ => { }, preGenerated: speech.Fixed))
        {
            await settings.SaveAsync(updated, Token);
            Assert.Equal(original, settings.ActiveDirectory);
            Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(speech.Fixed[Cue]));
        }
        File.Delete(Path.Combine(updated, "manifest.json"));
        File.Delete(Path.Combine(original, "manifest.json"));
        // Test the same implicit enablement path used by the navigation plugin.
        var options = SpeechOptions.Load(root);
        Assert.True(options.Enabled);
        var restartedSettings = new SpeechPackSettings(root);
        await using var restarted = new ReloadableSpeech(options, restartedSettings, create: _ => new Local());
        Assert.Equal(updated, restartedSettings.Read().ActiveDirectory);
        Assert.Equal(new byte[] { 2, 0 }, PcmAudio.Read(restarted.Fixed[Cue]));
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
        await using var queue = new SpeechPreparationCache(preparedOnly, _ => { }, cancellationToken: Token, preGenerated: preparedOnly.Fixed);
        var player = new Player();
        await using var playback = new GuidancePlaybackManager(queue, player, () => "tone.wav", cancellationToken: Token);
        playback.Notify("recovery", new("cue", Cue));
        Assert.Equal("tone.wav", await player.Played.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Contains(log, message => message.Contains("Could not restore the last applied speech snapshot") && message.Contains(Path.GetFileName(sourceWav)));
        Assert.Contains(log, message => message.Contains("Could not restore the speech pack from its source directory") && message.Contains(source));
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
