extern alias SpeechTool;

using System.Text.Json;
using LinkEts2Nav.Speech;
using LinkEts2Nav.SpeechProtocol;
using WorkerJob = SpeechTool::LinkEts2Nav.SpeechProtocol.GenerationJob;
using WorkerReply = SpeechTool::LinkEts2Nav.SpeechProtocol.GenerationReply;

namespace LinkEts2Nav.UnitTests;

public sealed class SharedSpeechPackGenerationTests : IDisposable
{
    private const string Text = "进入Oslo城区。";
    private static readonly SpeechContent Content = new(Names: new("进入", "Oslo", "城区。", "进入城区。"));
    private readonly string root = Directory.CreateTempSubdirectory("shared-pack-generation-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private WorkerJob Job(string cache) => new("", "model", "voice", null, "{}", "", "",
        [new(Text, 1, 0, Content)], "", Path.Combine(root, cache), "", 5);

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
        var settingsJob = Job("settings-cache");
        var routeJob = Job("route-cache");
        // Matching ordinary entries are valid for whole playback, but cannot do the timed work.
        foreach (var job in new[] { settingsJob, routeJob })
        {
            string whole = Path.Combine(job.CacheDirectory, "profile", SpeechPack.FileName(Text));
            var ordinary = Carrier(timed: true);
            PcmAudio.Write(whole, ordinary.Samples);
            File.WriteAllText(whole + ".sha256", SpeechPackFormat.HashFile(whole));
            File.WriteAllText(whole + ".timestamps.json", JsonSerializer.Serialize(ordinary.Timestamps));
        }
        var (settings, requests, progress) = await Settings(settingsJob, "settings-pack", canCut: true);
        var route = new V1SpeechGeneration(0, 5, Path.Combine(routeJob.CacheDirectory, "profile"), "model", "voice", true, []);
        string routeOutput = Path.Combine(root, "route-pack");
        var routeRequests = new List<(string Text, bool Timed)>();
        route.PlanOrdered(Jobs(), Token);
        await route.GenerateAsync(routeOutput, Recorder(routeRequests), Token);

        Assert.Equal(new[] { (Text, true) }, requests);
        Assert.Equal(requests, routeRequests);
        Assert.Equal(5, progress.IssuedUnits);
        Assert.Equal(progress.IssuedUnits, route.Report().IssuedUnits);
        Assert.Equal(3, progress.ComposedCount);
        foreach (var job in Jobs().Where(job => job.Fragment is not null))
        {
            string file = Path.Combine("Navigation", SpeechPack.FileName(job.Key));
            Assert.Equal(File.ReadAllBytes(Path.Combine(routeOutput, file)), File.ReadAllBytes(Path.Combine(settings, file)));
        }
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(settings, "context-provenance.json")));
        Assert.Equal(3, report.RootElement.GetArrayLength());
        Assert.All(report.RootElement.EnumerateArray(), item =>
        {
            Assert.Equal(Text, item.GetProperty("Fragment").GetProperty("CarrierText").GetString());
            Assert.Equal("model", item.GetProperty("Model").GetString());
            Assert.Equal("voice", item.GetProperty("Voice").GetString());
            Assert.Equal(64, item.GetProperty("SourcePcmSha256").GetString()!.Length);
        });
        var (_, reused, cached) = await Settings(settingsJob, "cached-pack", canCut: false);
        Assert.Empty(reused);
        Assert.Equal(0, cached.IssuedUnits);
        Assert.Equal(3, cached.ComposedCount);
    }

    [Fact]
    public async Task WithoutCutPointsOnlyTheWholeCueIsRequested()
    {
        var (path, requests, progress) = await Settings(Job("whole-cache"), "whole", canCut: false);
        Assert.Equal(new[] { (Text, false) }, requests);
        Assert.Equal(5, progress.IssuedUnits);
        Assert.Equal(1, progress.WholeCount);
        Assert.False(Directory.Exists(Path.Combine(path, "Navigation")));
    }

    [Fact]
    public async Task InvalidAlignmentFailsWithTheSpecificFragmentAndKeepsTheExistingPack()
    {
        string existing = Path.Combine(root, "previous");
        await SpeechPackBuilder.BuildAsync(existing, "model", "voice", [Text],
            (_, _) => Task.FromResult(new byte[] { 7, 0 }), cancellationToken: Token);
        string manifest = Path.Combine(existing, "manifest.json");
        byte[] before = File.ReadAllBytes(manifest);
        string stage = Path.Combine(root, "failed");
        var requests = new List<(string Text, bool Timed)>();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => PopularSpeechPack.BuildRecordings(
            Job("invalid-cache") with { SourcePack = existing }, "profile", null, Recorder(requests, invalid: true),
            true, Directory.CreateDirectory(stage), new(), _ => {}, Token));
        Assert.Equal(new[] { (Text, true) }, requests);
        Assert.Equal(Jobs()[0].Key, failure.Data["SpeechFragment"]);
        Assert.Equal(before, File.ReadAllBytes(manifest));
        Assert.Empty(Directory.GetFiles(stage, "*.wav", SearchOption.AllDirectories));
    }

    private async Task<(string Directory, List<(string Text, bool Timed)> Requests, WorkerReply Progress)> Settings(
        WorkerJob job, string output, bool canCut)
    {
        string dir = Path.Combine(root, output);
        var requests = new List<(string Text, bool Timed)>();
        WorkerReply? last = null;
        await PopularSpeechPack.BuildRecordings(job, "profile", null, Recorder(requests), canCut,
            Directory.CreateDirectory(dir), new(), progress => last = progress, Token);
        return (dir, requests, last!);
    }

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
