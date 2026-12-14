using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;
using LinkEts2Nav.Map;
using System.Numerics;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "TrafficRules")]
public sealed class LateWarningTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "nav-late-" + Guid.NewGuid().ToString("N"));
    private sealed class Synth : ISpeechSynthesizer
    {
        public int Calls;
        public Task<string> SynthesizeAsync(string text, CancellationToken token)
        { Calls++; throw new Exception("Pre-generated warning must not require inference."); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    [Fact]
    public async Task FirstConfirmedTargetAt150MetersPlaysExactPreparedSentenceWithoutInference()
    {
        string text = "两百米内，有测速照相。", name = SpeechPack.FileName(text);
        string path = Path.Combine(root, name);
        PcmAudio.Write(path, [1, 0, 2, 0]);
        File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(
            new PackManifest(1, "model", "voice", [new(text, name, SpeechPack.Hash(File.ReadAllBytes(path)))])));
        var preloaded = SpeechPackResources.ValidateSource(root, TestContext.Current.CancellationToken).Fixed;
        var synth = new Synth();
        var played = new List<string>();
        await using var announcer = new PlannedSpeechAnnouncer(synth, preGenerated: preloaded);
        var engine = new CameraWarningEngine();
        var now = DateTimeOffset.UtcNow;
        WarningSnapshot Snapshot(CameraApproach approach) => new("session", false, true, now,
            [new CameraCandidate("camera", approach, 145, 150)]);
        Assert.Empty(engine.Update(Snapshot(CameraApproach.Unknown), now));
        var warning = Assert.Single(engine.Update(Snapshot(CameraApproach.UnavoidableAhead), now));
        Assert.Equal(200, warning.StageDistanceMeters);
        Assert.True(SpeechTestPlayback.TryStart(announcer.PreparationCache, PlannedSpeechAnnouncer.Text(warning.StageDistanceMeters,warning.DistanceMeters,warning.FirstConfirmedInside200Meters,warning.SpeedLimitKph,warning.Kind), played.Add));
        Assert.Equal(path, Assert.Single(played));
        Assert.Equal(0, synth.Calls);
        Assert.Empty(engine.Update(Snapshot(CameraApproach.UnavoidableAhead), now));
    }

    [Fact]
    public void CorruptPreloadedAudioIsNotPlayed()
    {
        Directory.CreateDirectory(root);
        string text = "两百米内，有测速照相。", name = SpeechPack.FileName(text);
        File.WriteAllText(Path.Combine(root, name), new string('x', 44));
        File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(
            new PackManifest(1, "model", "voice", [new(text, name, "invalid")])));
        Assert.Throws<InvalidDataException>(()=>SpeechPackResources.ValidateSource(root, TestContext.Current.CancellationToken).Fixed);
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
