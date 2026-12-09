extern alias SpeechTool;

using System.Text.Json;
using LinkEts2Nav.Speech;
using LinkEts2Nav.SpeechProtocol;
using WorkerJob = SpeechTool::LinkEts2Nav.SpeechProtocol.GenerationJob;
using WorkerReply = SpeechTool::LinkEts2Nav.SpeechProtocol.GenerationReply;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "SpeechToolProtocol")]
public sealed class SharedSpeechPackGenerationTests : IDisposable
{
    private const string Text = "进入Oslo城区。";
    private static readonly SpeechContent Content = new(Names: new("进入", "Oslo", "城区。", "进入城区。"));
    private readonly string root = Directory.CreateTempSubdirectory("shared-pack-generation-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private WorkerJob Job(string output, string? mode = null, long budget = 5) =>
        new("", "model", "voice", null, "{}", "", "", [new(Text, 1, 0, Content)],
            output, root, budget, ExistingMode: mode);

    private static V1SpeechJob[] Jobs()
    {
        var parts = SpeechFragmentPlan.Resolve(new(Text, Content));
        string[] fills = parts.Where(part => !part.Fixed).Select(part => part.Text).ToArray();
        return [..parts.Select(part => new V1SpeechJob(part.Key, part.Text,
            new(part.Text, Text, fills, part.Start, part.Start + part.Text.Length))), new(Text, Text, null)];
    }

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

    [Fact]
    public async Task WithoutCutPointsOnlyTheWholeCueIsRequested()
    {
        var requests = new List<(string Text, bool Timed)>();
        var report = await Generate(Job("whole"), requests, settings: true, canCut: false);
        Assert.Equal(new[] { (Text, false) }, requests);
        Assert.Equal(5, report.IssuedUnits);
        Assert.False(Directory.Exists(Path.Combine(root, "whole", "Navigation")));
    }

    [Fact]
    public async Task OrdinaryWholeWithTimestampsCannotBeUsedForACut()
    {
        string output = Path.Combine(root, "ordinary");
        var pack = await SpeechPackBuilder.BuildAsync(output, "model", "voice", [Text],
            (_, _) => Task.FromResult(Carrier(timed: true).Samples), cancellationToken: Token);
        File.WriteAllText(Path.Combine(output, pack.Entries[0].File + ".timestamps.json"),
            JsonSerializer.Serialize(Carrier(timed: true).Timestamps));
        var requests = new List<(string Text, bool Timed)>();
        await Generate(Job("ordinary", "reuse"), requests, settings: false, Jobs().Where(job => job.Fragment is not null));
        Assert.Equal(new[] { (Text, true) }, requests);
    }

    [Fact]
    public async Task InvalidAlignmentFailsWithTheSpecificFragmentAndKeepsTheExistingPack()
    {
        string existing = Path.Combine(root, "previous");
        await SpeechPackBuilder.BuildAsync(existing, "model", "voice", [Text],
            (_, _) => Task.FromResult(new byte[] { 7, 0 }), cancellationToken: Token);
        string manifest = Path.Combine(existing, "manifest.json");
        byte[] before = File.ReadAllBytes(manifest);
        var requests = new List<(string Text, bool Timed)>();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Generate(Job("previous", "replace"), requests, settings: true, invalid: true));
        Assert.Equal(new[] { (Text, true) }, requests);
        Assert.Equal(Jobs()[0].Key, failure.Data["SpeechFragment"]);
        Assert.Equal(before, File.ReadAllBytes(manifest));
        Assert.Single(Directory.GetFiles(existing, "*.wav", SearchOption.AllDirectories));
    }

    private async Task<V1SpeechReport> Generate(WorkerJob job, List<(string Text, bool Timed)> requests,
        bool settings, IEnumerable<V1SpeechJob>? jobs = null, bool canCut = true, bool invalid = false) =>
        (await SpeechPackPublication.RunAsync(job, "profile", canCut, Recorder(requests, invalid), planner =>
        {
            planner.PlanOrdered(jobs ?? (settings ? PopularSpeechPack.OrderedJobs(job.Candidates) : Jobs()), Token);
            return true;
        }, 0, [], null, Token))!;

    private static Func<string, bool, Action, CancellationToken, Task<V1SpeechGeneration.Carrier>> Recorder(
        List<(string Text, bool Timed)> requests, bool invalid = false) => (text, timed, charge, token) =>
    {
        token.ThrowIfCancellationRequested();
        Assert.Equal(Text, text);
        charge();
        requests.Add((text, timed));
        return Task.FromResult(Carrier(timed, invalid));
    };

    private static V1SpeechGeneration.Carrier Carrier(bool timed, bool invalid = false)
    {
        byte[] pcm = new byte[144];
        pcm[0] = 1;
        pcm[48] = 2;
        pcm[96] = 3;
        using var output = JsonDocument.Parse("""
            {"type":"sentence-end","original_text":"进入Oslo城区。","sentence":{"index":0,"words":[
            {"text":"进入","begin_index":0,"end_index":2,"begin_time":0,"end_time":1},
            {"text":"Oslo","begin_index":2,"end_index":6,"begin_time":1,"end_time":2},
            {"text":"城区。","begin_index":6,"end_index":9,"begin_time":2,"end_time":3}]}}
            """);
        return new(pcm, timed ? new(1, Text, SpeechPack.Hash(pcm), invalid ? [] : [new(output.RootElement.Clone(), 72)]) : null);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
