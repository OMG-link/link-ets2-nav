using System.Net;
using System.Text.Json;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;
using LinkEts2Nav.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace LinkEts2Nav.UnitTests;

[CollectionDefinition("Local speech API", DisableParallelization = true)]
public sealed class LocalSpeechApiCollection;

[Collection("Local speech API")]
[Trait("Group", "SpeechAssets")]
public sealed class PopularSpeechPackTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("nav-popular-test-").FullName;
    private const string Secret = "test-only-local-credential";
    private readonly SpeechPackGeneration generation;
    private readonly SpeechPackSettings settings;
    private SpeechUsageSnapshot? liveUsage;
    private readonly string? priorNoProxy = Environment.GetEnvironmentVariable("no_proxy");
    private SpeechPackGenerationRequest request = new("", "my-model", "my-voice", Secret);
    private string Output => settings.Read().ResolvedDirectory;
    private string Usage => Path.Combine(root, "Cache", "LinkEts2Nav", "SpeechUsage", "summary.json");
    private string Manifest => Path.Combine(Output, "manifest.json");

    public PopularSpeechPackTests()
    {
        // Let the fake server observe the worker's socket, including disconnects. This testhost and
        // its child are isolated from other tests and no persistent system/user variables are changed.
        string? bypass = priorNoProxy ?? Environment.GetEnvironmentVariable("NO_PROXY");
        Environment.SetEnvironmentVariable("no_proxy", string.IsNullOrEmpty(bypass) ? "127.0.0.1,localhost" : bypass + ",127.0.0.1,localhost",
            EnvironmentVariableTarget.Process);
        settings = new(root);
        generation = new(root, settings, () => liveUsage, typeof(SpeechPack).Assembly.Location);
    }

    private async Task<SpeechPackGenerationStatus> Finished()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        while (generation.Status.Phase == SpeechPackGenerationPhase.Running) await Task.Delay(10, stop.Token);
        return generation.Status;
    }

    private async Task<SpeechPackGenerationStatus> Run(long budget, SpeechPackGenerationPhase expected = SpeechPackGenerationPhase.Succeeded)
    {
        Assert.True(generation.TryStart(request with { Budget = budget, ExistingMode = "reuse" }));
        var result = await Finished();
        Assert.True(result.Phase == expected, result.ToString());
        Assert.Equal(budget, result.Budget);
        if (expected == SpeechPackGenerationPhase.Succeeded)
        {
            Assert.Equal(Output, result.OutputDirectory);
            Assert.Equal(result.Total, result.Completed);
            Assert.Equal(result.Completed, result.WholeCount + result.ComposedCount);
            Assert.InRange(result.IssuedUnits, 0L, budget);
        }
        return result;
    }

    private async Task SubmitFromSettings(object requestBody)
    {
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.ContentType = "application/json";
        using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(requestBody));
        context.Request.Body = body;
        context.Request.ContentLength = body.Length;
        var result = await PlayerSettingsServer.Generate(context.Request, generation, TestContext.Current.CancellationToken);
        Assert.Equal(202, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task PreviewNormalizesPathsAndHashesAudioConfigurationWithoutTheApiKey()
    {
        SaveConfig("https://example.invalid/speech");
        async Task<JsonElement> Preview(SpeechPackGenerationRequest form) => JsonSerializer.SerializeToElement(
            await generation.PreviewAsync(form with { Budget = 12 }, TestContext.Current.CancellationToken));
        var preview = await Preview(request);
        string path = preview.GetProperty("Directory").GetString()!;
        Assert.Equal(Path.Combine(root, "SpeechPacks", "LinkEts2Nav"), Path.GetDirectoryName(path));
        Assert.Matches("^[A-F0-9]{64}$", Path.GetFileName(path));
        Assert.Equal(path, (await Preview(request with { ApiKey = "another-key" })).GetProperty("Directory").GetString());
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(path).FullName, "manifest.json"), "{}");
        string relative = Path.GetRelativePath(root, path) + Path.DirectorySeparatorChar;
        var existing = await Preview(request with { OutputDirectory = relative });
        Assert.Equal(path, existing.GetProperty("Directory").GetString());
        Assert.True(existing.GetProperty("HasPack").GetBoolean());
        Assert.True(existing.GetProperty("HasUnknown").GetBoolean());
        SaveConfig("https://example.invalid/speech", speed: 2);
        Assert.NotEqual(path, (await Preview(request)).GetProperty("Directory").GetString());
    }

    [Theory]
    [InlineData("api")]
    [InlineData("local")]
    public async Task SettingsUseTheSameSixUnitsForTheApiAndKokoro(string source)
    {
        const string cue = "五百米后，左转";
        string modelDirectory = Environment.GetEnvironmentVariable("ETS2NAV_TEST_KOKORO_MODEL") ?? "";
        Assert.SkipWhen(source == "local" && !File.Exists(Path.Combine(modelDirectory, "model.onnx")),
            "Set ETS2NAV_TEST_KOKORO_MODEL to a local Kokoro model directory.");
        var heard = new System.Collections.Concurrent.ConcurrentQueue<string>();
        byte[] wave = Wave();
        await using var api = await StartApi(async context =>
        {
            using var json = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            heard.Enqueue(json.RootElement.GetProperty("input").GetString()!);
            await context.Response.Body.WriteAsync(wave, context.RequestAborted);
        });
        string settingsDirectory = Directory.CreateDirectory(Path.Combine(root, "Settings")).FullName;
        if (source == "local")
            File.WriteAllText(Path.Combine(settingsDirectory, "LinkEts2Nav.Speech.json"),
                JsonSerializer.Serialize(new { modelDirectory, cacheDirectory = "kokoro-cache" }));
        string localCache = Path.Combine(root, "kokoro-cache");
        int LocalRecordings() => Directory.Exists(localCache) ? Directory.GetFiles(localCache, "*.wav").Length : 0;
        Task Submit(string budget) => SubmitFromSettings(new { source, budget, endpoint = api.Urls.Single() + "/speak",
            model = "model", voice = "voice", existingMode = "reuse" });
        SaveUsage((cue, 10, 0));

        await Submit("5");
        var limited = await Finished();
        Assert.Equal(SpeechPackGenerationPhase.Failed, limited.Phase);
        Assert.Contains("字／单词", limited.Message);
        Assert.Equal(0, limited.IssuedUnits);
        Assert.Empty(heard);
        Assert.Equal(0, LocalRecordings());

        await Submit("6");
        var full = await Finished();
        Assert.True(full.Phase == SpeechPackGenerationPhase.Succeeded, full.Message);
        var page = JsonSerializer.SerializeToElement(PlayerSettingsServer.GenerationStatus(full));
        Assert.Equal("6", page.GetProperty("budget").GetString());
        Assert.Equal("6", page.GetProperty("issuedUnits").GetString());
        Assert.Equal(cue, Assert.Single(SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Fixed).Key);
        Assert.Equal(0, LocalRecordings());
        Assert.Equal(source == "api" ? [cue] : Array.Empty<string>(), heard.ToArray());

        await Submit("5");
        var cached = await Finished();
        Assert.True(cached.Phase == SpeechPackGenerationPhase.Succeeded, cached.Message);
        Assert.Equal(0, cached.IssuedUnits);
        Assert.Equal(cue, Assert.Single(SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Fixed).Key);
        Assert.Equal(0, LocalRecordings());
        Assert.Equal(source == "api" ? [cue] : Array.Empty<string>(), heard.ToArray());
    }

    private void SaveUsage(params (string Text, int Plays, double Preparation)[] entries)
    {
        var collector = new SpeechUsageCollector();
        foreach (var e in entries)
        {
            for (int i = 0; i < e.Plays; i++) collector.Played(e.Text, SpeechPlaybackOrigin.Prepared);
            collector.Prepared(e.Text, e.Preparation, true);
        }
        for (int i = 0; i < 20; i++) collector.Played("fallback tone only", SpeechPlaybackOrigin.Fallback);
        var snapshot = collector.Capture();
        Directory.CreateDirectory(Path.GetDirectoryName(Usage)!);
        File.WriteAllText(Usage, JsonSerializer.Serialize(snapshot with { Entries = snapshot.Entries.Reverse().ToArray() }));
    }

    private void SaveConfig(string endpoint, int speed = 1)
    {
        var body = JsonSerializer.Serialize(new { model = "{{model}}", voice = "{{voice}}", parameters = new { speed },
            input = new[] { new { text = "{{text}}" } } });
        request = new(endpoint, "my-model", "my-voice", Secret, RequestTemplate: body, AuthHeader: "X-Test-Key", AuthPrefix: "");
    }

    private static async Task<WebApplication> StartApi(RequestDelegate serve)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapPost("/speak", serve);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private byte[] Wave()
    {
        string path = Path.Combine(root, "test.wav");
        PcmAudio.Write(path, [2, 0, 3, 0]);
        return File.ReadAllBytes(path);
    }

    [Fact] public async Task UsesActualPlaybackRankingAndKeepsVerifiedWholeRecordings()
    {
        const string first = "右转。", second = "含有换引号 \" 和 {{voice}} 的原文。";
        var received = new List<string>();
        byte[] wave = Wave();
        await using var api = await StartApi(async context =>
        {
            Assert.Equal(Secret, context.Request.Headers["X-Test-Key"].ToString());
            using var doc = await JsonDocument.ParseAsync(context.Request.Body);
            var body = doc.RootElement;
            Assert.Equal("my-model", body.GetProperty("model").GetString());
            Assert.Equal("my-voice", body.GetProperty("voice").GetString());
            received.Add(body.GetProperty("input")[0].GetProperty("text").GetString()!);
            context.Response.ContentType = "audio/wav";
            await context.Response.Body.WriteAsync(wave);
        });
        string endpoint = api.Urls.Single() + "/speak";
        SaveConfig(endpoint);
        SaveUsage(("B", 3, 2), (second, 3, 20), ("A", 3, 2), (first, 7, 0), ("prepared only", 0, 999));
        long firstBudget = 3 + SpeechBudgetUnits.Count(second);
        Assert.Equal(firstBudget, (await Run(firstBudget)).IssuedUnits);
        Assert.Equal(new[] { first, second, "A" }, received);
        var pack = JsonSerializer.Deserialize<PackManifest>(File.ReadAllText(Manifest))!;
        Assert.Equal(received.Order(), pack.Entries.Select(e => e.Text).Order());
        Assert.Equal("my-model", pack.Model); Assert.Equal("my-voice", pack.Voice);
        var preloaded = SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Fixed;
        Assert.Equal(3, preloaded.Count);
        foreach (string chosen in received) Assert.Equal(new byte[] { 2, 0, 3, 0 }, PcmAudio.Read(preloaded[chosen]));
        Assert.DoesNotContain(Secret, File.ReadAllText(Manifest));
        var expanded = await Run(long.MaxValue); // Only four phrases have actually played, and three are already paid for.
        Assert.Equal(1, expanded.IssuedUnits);
        Assert.Equal(4, expanded.WholeCount);
        Assert.Equal(new[] { first, second, "A", "B" }, received);
        var sameTarget = Output;
        SaveConfig(endpoint, 2);
        Assert.Equal(0, (await Run(1, SpeechPackGenerationPhase.Failed)).IssuedUnits);
        Assert.Equal(sameTarget, Output);
        request = request with { OutputDirectory = sameTarget };
        Assert.Equal(0, (await Run(1)).IssuedUnits);
        Assert.Equal(new[] { first, second, "A", "B" }, received);
        Assert.Contains(first, SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Fixed.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedRequestOrInvalidWaveLeavesPreviousPackAndAccompanyingFilesIntact(bool statusError)
    {
        byte[] wave = Wave();
        var received = new List<string>();
        await using var api = await StartApi(async context =>
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body);
            string text = doc.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!;
            received.Add(text);
            if (text == "fail")
            {
                context.Response.StatusCode = statusError ? 429 : 200;
                await context.Response.WriteAsync(Secret);
            }
            else await context.Response.Body.WriteAsync(wave);
        });
        SaveConfig(api.Urls.Single() + "/speak");
        SaveUsage(("old", 1, 0));
        await Run(1);
        string initialOutput = Output;
        string names = Path.Combine(Output, "CityNames");
        await SpeechPackBuilder.BuildAsync(names, "original", "voice", ["Oslo"], (_, _) => Task.FromResult(new byte[] { 2, 0 }),
            cancellationToken: TestContext.Current.CancellationToken);
        var original = File.ReadAllBytes(Manifest);
        SaveUsage(("new", 9, 0), ("fail", 8, 0));
        var error = await Run(2, SpeechPackGenerationPhase.Failed);
        Assert.Equal(2, error.IssuedUnits);
        Assert.Contains(statusError ? "429" : "WAV", error.Message);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.Equal(initialOutput, Output);
        Assert.Equal(new[] { "old", "new", "fail" }, received);
        Assert.Equal(original, File.ReadAllBytes(Manifest));
        Assert.Contains("Oslo", SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Names.Keys);
        Assert.Equal(new[] { "old" }, SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Fixed.Keys);
        Assert.False(File.Exists(Path.Combine(Output, SpeechPack.FileName("new"))));
        SaveUsage(("later", 2, 0));
        await Run(1);
        Assert.Equal(Output, settings.Read().ResolvedDirectory);
        Assert.Contains("Oslo", SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Names.Keys);
        Assert.Equal(initialOutput, Output);
    }

    [Fact] public async Task ValidatesBudgetAndIndividualUsageRecordsBeforeSynthesis()
    {
        int calls = 0;
        await using var api = await StartApi(_ => { calls++; return Task.CompletedTask; });
        SaveConfig(api.Urls.Single() + "/speak");
        SaveUsage(("never played", 0, 999));
        Assert.Contains("播放", (await Run(2, SpeechPackGenerationPhase.Failed)).Message);
        Assert.Contains("预算", (await Run(0, SpeechPackGenerationPhase.Failed)).Message);
        SaveUsage((new string('词', 2049), 1, 0));
        await Run(33000, SpeechPackGenerationPhase.Failed);
        SaveUsage(("spoken", 1, 0));
        File.WriteAllText(Usage, """{"Schema":1,"MetricVersion":2,"Entries":[]}""");
        await Run(1, SpeechPackGenerationPhase.Failed);
        Assert.Equal(0, calls);
        Assert.False(Directory.Exists(Output));
    }

    [Fact] public async Task MoreThan256PlayedPhrasesCanAllBeCoveredByOneNewInput()
    {
        byte[] wave = Wave();
        string source = Directory.CreateDirectory(Path.Combine(root, "recorded")).FullName;
        string[] recorded = Enumerable.Range(0, 257).Select(i => "recorded " + i).ToArray();
        var entries = new List<PackEntry>();
        foreach (string text in recorded)
        {
            string file = SpeechPack.FileName(text);
            File.WriteAllBytes(Path.Combine(source, file), wave);
            entries.Add(new(text, file, SpeechPack.Hash(wave)));
        }
        await File.WriteAllTextAsync(Path.Combine(source, "manifest.json"),
            JsonSerializer.Serialize(new PackManifest(1, "recorded", "voice", entries.ToArray())), TestContext.Current.CancellationToken);
        await settings.SaveAsync(source, TestContext.Current.CancellationToken);
        var requested = new List<string>();
        await using var api = await StartApi(async context =>
        {
            using var json = await JsonDocument.ParseAsync(context.Request.Body);
            requested.Add(json.RootElement.GetProperty("input")[0].GetProperty("text").GetString()!);
            await context.Response.Body.WriteAsync(wave);
        });
        SaveConfig(api.Urls.Single() + "/speak");
        request = request with { OutputDirectory = source };
        SaveUsage(recorded.Select(text => (text, 2, 0d)).Append(("last uncached", 1, 0d)).ToArray());
        var result = await Run(2);
        Assert.Equal(258, result.WholeCount);
        Assert.Equal(2, result.IssuedUnits);
        Assert.Equal(new[] { "last uncached" }, requested);
        Assert.Equal(258, SpeechPackResources.ValidateSource(Output, TestContext.Current.CancellationToken).Fixed.Count);
    }

    [Fact] public async Task CancellingThePrivateWorkerPreservesTheActivePackAndRetriesUnpublishedRecordings()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] wave = Wave();
        var received = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bool hang = true;
        await using var api = await StartApi(async context =>
        {
            Assert.Equal("Bearer " + Secret, context.Request.Headers.Authorization.ToString());
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            string text = doc.RootElement.GetProperty("input").GetString()!;
            received.Enqueue(text);
            if (text == "two" && Volatile.Read(ref hang))
            {
                context.Response.ContentType = "audio/wav";
                context.Response.ContentLength = 16 * 1024 * 1024;
                try
                {
                    // Keep an actual response in flight so Kestrel observes a disconnected reader
                    // on Windows as well as a reset before the provider sends response headers.
                    while (true)
                    {
                        await context.Response.Body.WriteAsync(wave, context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                        inFlight.TrySetResult();
                        await Task.Delay(25, context.RequestAborted);
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or IOException) { aborted.TrySetResult(); }
                return;
            }
            await context.Response.Body.WriteAsync(wave);
        });
        request = new(api.Urls.Single() + "/speak", "model", "voice", Secret, 3);
        SaveUsage(("old disk text", 5, 0));
        await Run(3);
        string old = Output;
        string reserved = Path.Combine(root, "next");
        await SpeechPackBuilder.BuildAsync(reserved, "recorded", "voice", ["existing target"],
            (_, _) => Task.FromResult(new byte[] { 2, 0 }), cancellationToken: TestContext.Current.CancellationToken);
        var originalTarget = File.ReadAllBytes(Path.Combine(reserved, "manifest.json"));
        request = request with { OutputDirectory = reserved };
        var collector = new SpeechUsageCollector();
        foreach (string text in new[] { "one", "two", "one", "three", "two", "one" }) collector.Played(text, SpeechPlaybackOrigin.Prepared);
        liveUsage = collector.Capture();
        Assert.True(generation.TryStart(request with { ExistingMode = "reuse" }));
        await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.False(generation.TryStart(request));
        using var progressTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        progressTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (generation.Status.Completed == 0) await Task.Delay(10, progressTimeout.Token);
        Assert.Equal(1, generation.Status.Completed);
        var busy = await Assert.ThrowsAsync<SpeechPackDirectoryReservedException>(() =>
            generation.SelectPackAsync(reserved, TestContext.Current.CancellationToken));
        Assert.Contains("reserved by an active generation job", busy.Message);
        var response = await SpeechManifestMetadataTests.Import(reserved, generation, TestContext.Current.CancellationToken);
        Assert.Equal(409, response.Status);
        Assert.Contains("正在写入", response.Message);
        Assert.Equal(old, (await generation.SelectPackAsync(old, TestContext.Current.CancellationToken)).Directory);
        await generation.CancelAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(SpeechPackGenerationPhase.Cancelled, (await Finished()).Phase);
        Assert.Equal(2, generation.Status.IssuedUnits);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(old, Output);
        Assert.False(generation.TryCancel());
        Assert.Equal(originalTarget, File.ReadAllBytes(Path.Combine(reserved, "manifest.json")));
        Volatile.Write(ref hang, false);
        await Run(3);
        Assert.Equal(new[] { "old disk text", "one", "two", "one", "two", "three" }, received);
        foreach (var file in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories))
            Assert.DoesNotContain(Secret, File.ReadAllText(file));
        Assert.DoesNotContain(Secret, request.ToString());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("no_proxy", priorNoProxy, EnvironmentVariableTarget.Process);
        Directory.Delete(root, recursive: true);
    }
}
