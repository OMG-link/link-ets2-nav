extern alias SpeechTool;

using System.Text.Json;
using LinkEts2Nav.Speech;
using LinkEts2Nav.SpeechProtocol;
using WorkerJob = SpeechTool::LinkEts2Nav.SpeechProtocol.GenerationJob;
using WorkerReply = SpeechTool::LinkEts2Nav.SpeechProtocol.GenerationReply;

namespace LinkEts2Nav.UnitTests;

public sealed partial class SharedSpeechPackGenerationTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "SpeechToolProtocol")]
    [Fact]
    public async Task OrderedSettingsAndRouteJobsShareTheSameRecordingAndCheckedClips()
    {
        var settingsJob = Job("settings-pack");
        var routeJob = Job("route-pack");
        var settingsRequests = new List<(string Text, bool Timed)>();
        var routeRequests = new List<(string Text, bool Timed)>();
        var settings = await Generate(settingsJob, settingsRequests, settings: true);
        var route = await Generate(routeJob, routeRequests, settings: false);
        Assert.Equal(new[] { (Text, true) }, settingsRequests);
        Assert.Equal(settingsRequests, routeRequests);
        Assert.Equal(5, settings.IssuedUnits);
        Assert.Equal(settings.IssuedUnits, route.IssuedUnits);
        Assert.Equal(JsonSerializer.Serialize(settings.Selection), JsonSerializer.Serialize(route.Selection));
        string routeOutput = Path.Combine(root, routeJob.OutputDirectory), settingsOutput = Path.Combine(root, settingsJob.OutputDirectory);
        foreach (var file in Directory.GetFiles(routeOutput, "*", SearchOption.AllDirectories))
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(settingsOutput, Path.GetRelativePath(routeOutput, file))));

        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(settingsOutput, "context-provenance.json")));
        Assert.Equal(3, report.RootElement.GetArrayLength());
        Assert.All(report.RootElement.EnumerateArray(), item =>
        {
            Assert.Equal(Text, item.GetProperty("Fragment").GetProperty("CarrierText").GetString());
            Assert.Equal("model", item.GetProperty("Model").GetString());
            Assert.Equal("voice", item.GetProperty("Voice").GetString());
            Assert.Equal("profile", item.GetProperty("Profile").GetString());
            Assert.Equal(64, item.GetProperty("WavSha256").GetString()!.Length);
        });

        var added = new V1SpeechJob("v1/test/进入", "进入", new("进入", Text, ["Oslo"], 0, 2));
        foreach (var (job, useSettings) in new[] { (routeJob, true), (settingsJob, false) })
        {
            var requests = new List<(string Text, bool Timed)>();
            var reuse = await Generate(job with { ExistingMode = "reuse", Budget = 1 }, requests, useSettings, canCut: false);
            Assert.Empty(requests);
            Assert.Equal(0, reuse.IssuedUnits);
            Assert.Equal(3, reuse.Selection.Count);
            string output = Path.Combine(root, job.OutputDirectory);
            var before = SpeechPackFormat.ReadManifest(Path.Combine(output, "Navigation", "manifest.json"));
            await Generate(job with { ExistingMode = "reuse" }, requests, useSettings, [added]);
            Assert.Equal(new[] { (Text, true) }, requests);
            var after = SpeechPackFormat.ReadManifest(Path.Combine(output, "Navigation", "manifest.json"));
            foreach (var entry in before.Entries) Assert.Contains(entry, after.Entries);
            Assert.Contains(after.Entries, entry => entry.Text == added.Key);
            var playback = new SpeechPack(output, Path.Combine(root, "playback"));
            Assert.Equal(SpeechAudioSource.RecordedFragments, playback.Render(new(Text, Content), _ => throw new InvalidOperationException(), preparedOnly: true).Source);
        }
    }
}
