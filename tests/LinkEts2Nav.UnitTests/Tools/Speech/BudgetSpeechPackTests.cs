using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using LinkEts2Nav.Speech;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LinkEts2Nav.UnitTests;

[Collection("Local speech API")]
[Trait("Group", "SpeechAssets")]
public sealed class BudgetSpeechPackTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("nav-budget-").FullName;
    private readonly ConcurrentQueue<string> spoken = new();
    private sealed record Candidate(string Text, long PlayedCount, double PreparationMilliseconds = 0);
    private const string Template = """{"input":"{{text}}","model":"{{model}}","voice":"{{voice}}"}""";

    private async Task<WebApplication> Api(Func<string, byte> sample)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        async Task<string> Input(HttpContext ctx)
        {
            Assert.Equal("fake-only", ctx.Request.Headers["X-Test"].ToString());
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body);
            Assert.Equal("model", body.RootElement.GetProperty("model").GetString());
            Assert.Equal("voice", body.RootElement.GetProperty("voice").GetString());
            return body.RootElement.GetProperty("input").GetString()!;
        }
        app.MapPost("/speak", async ctx =>
        {
            string text = await Input(ctx);
            spoken.Enqueue(text);
            string path = Path.Combine(root, "response.wav");
            PcmAudio.Write(path, [sample(text), 0]);
            await ctx.Response.SendFileAsync(path);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private async Task<JsonElement> Run(WebApplication server, string output, Candidate[] candidates, long budget, string? mode = null, bool allowUnknown = false)
    {
        string endpoint = server.Urls.Single();
        var job = new { Endpoint = endpoint + "/speak", Model = "model", Voice = "voice", ApiKey = "fake-only",
            RequestTemplate = Template, AuthHeader = "X-Test", AuthPrefix = "", Candidates = candidates,
            OutputDirectory = output, HostDirectory = root, ExistingMode = mode, AllowUnknown = allowUnknown, Budget = budget };
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false) };
        start.Environment["NO_PROXY"] = "127.0.0.1";
        start.ArgumentList.Add(typeof(SpeechPack).Assembly.Location);
        start.ArgumentList.Add("--pack-generation-worker");
        using var worker = Process.Start(start)!;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var errors = worker.StandardError.ReadToEndAsync(stop.Token);
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(job));
            await worker.StandardInput.FlushAsync(stop.Token);
            JsonElement final = default;
            while (await worker.StandardOutput.ReadLineAsync(stop.Token) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                final = doc.RootElement.Clone();
                Assert.InRange(final.GetProperty("IssuedUnits").GetInt64(), 0, budget);
                if (final.GetProperty("Kind").GetString() is not "progress") break;
            }
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(stop.Token);
            Assert.DoesNotContain("fake-only", await errors);
            return final;
        }
        finally { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
    }

    private PackManifest ReadPack(string pack) => JsonSerializer.Deserialize<PackManifest>(
        File.ReadAllText(Path.Combine(root, pack, "manifest.json")))!;

    [Fact]
    public async Task WholeOnlySourceKeepsVerifiedRecordingsAndImportedResources()
    {
        const string hot = "红灯即将变绿。", next = "五百米后，向左转。", original = "现有录音。", legacy = "旧的拼接。";
        await using var api = await Api(_ => 2);
        Candidate[] candidates = [new(hot, 40), new(next, 10), new(original, 7), new(legacy, 6)];
        string source = Path.Combine(root, "original");
        var manifest = await SpeechPackBuilder.BuildAsync(source, "import", "original", [original, "其他录音。", legacy],
            (_, _) => Task.FromResult<byte[]>([91, 0]), cancellationToken: TestContext.Current.CancellationToken);
        File.WriteAllText(Path.Combine(source, "manifest.json"), JsonSerializer.Serialize(manifest with
        {
            Entries = [.. manifest.Entries.Select(entry => entry with { Composed = entry.Text == legacy }),
                new("broken", "old-recording.wav", new string('0', 64))]
        }));
        string obsolete = Path.Combine(source, "old-recording.wav");
        PcmAudio.Write(obsolete, [3, 0]);
        string names = Directory.CreateDirectory(Path.Combine(source, "CityNames")).FullName;
        await File.WriteAllTextAsync(Path.Combine(names, "extra.txt"), "original language", TestContext.Current.CancellationToken);
        string journey = Directory.CreateDirectory(Path.Combine(source, "Journey")).FullName;
        File.WriteAllText(Path.Combine(journey, "manifest.json"), "{}");
        string navigation = Directory.CreateDirectory(Path.Combine(source, "Navigation")).FullName;
        File.WriteAllText(Path.Combine(navigation, "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(source, "context-provenance.json"), "{}");

        var before = File.ReadAllBytes(Path.Combine(source, "manifest.json"));
        var noMode = await Run(api, "original", candidates, 13);
        Assert.Equal("confirm", noMode.GetProperty("Code").GetString());
        var refused = await Run(api, "original", candidates, 13, "reuse");
        Assert.Equal("unknown", refused.GetProperty("Code").GetString());
        Assert.Empty(spoken);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(source, "manifest.json")));
        Assert.True(File.Exists(obsolete));

        var first = await Run(api, "original", candidates, 13, "reuse", allowUnknown: true);
        Assert.Equal("done", first.GetProperty("Kind").GetString());
        Assert.Equal(13, first.GetProperty("IssuedUnits").GetInt64());
        Assert.Equal(3, first.GetProperty("WholeCount").GetInt32());
        Assert.Equal(1, first.GetProperty("ComposedCount").GetInt32());
        Assert.Equal(new[] { hot, next }, spoken);

        var second = await Run(api, "original", candidates, 1, "reuse");
        Assert.Equal("done", second.GetProperty("Kind").GetString());
        Assert.Equal(0, second.GetProperty("IssuedUnits").GetInt64());
        Assert.Equal(2, spoken.Count);
        var after = ReadPack("original");
        Assert.Equal(5, after.Entries.Length);
        Assert.True(Assert.Single(after.Entries, entry => entry.Text == legacy).Composed);
        Assert.Equal(new byte[] { 91, 0 }, PcmAudio.Read(Path.Combine(source, SpeechPack.FileName(original))));
        Assert.True(File.Exists(Path.Combine(names, "extra.txt")));
        Assert.False(File.Exists(obsolete));
        Assert.False(File.Exists(Path.Combine(source, "context-provenance.json")));
        Assert.False(File.Exists(Path.Combine(journey, "manifest.json")));
        Assert.False(File.Exists(Path.Combine(navigation, "manifest.json")));

        var replacement = await Run(api, "original", [new(hot, 40)], 6, "replace");
        Assert.Equal("done", replacement.GetProperty("Kind").GetString());
        Assert.Equal(6, replacement.GetProperty("IssuedUnits").GetInt64());
        Assert.Equal(new[] { hot, next, hot }, spoken);
        Assert.Equal(hot, Assert.Single(ReadPack("original").Entries).Text);
        Assert.True(File.Exists(Path.Combine(names, "extra.txt")));
    }

    [Fact]
    public async Task PrefersTheMuchMoreFrequentlyHeardWholeOverAnExtraRareComposedPhrase()
    {
        const string prefix = "前方，", hot = "左转。", rare = "右转。";
        await using var api = await Api(_ => 2);
        var reply = await Run(api, "ranked", [new(prefix + hot, 100), new(prefix + rare, 1)], 4);
        Assert.Equal("done", reply.GetProperty("Kind").GetString());
        Assert.Equal(new[] { prefix + hot }, spoken);
        Assert.False(Assert.Single(ReadPack("ranked").Entries).Composed);
    }

    [Fact]
    public async Task StopsAtTheFirstUnaffordableCueInsteadOfChoosingACheaperOne()
    {
        await using var api = await Api(_ => 2);
        var good = await Run(api, "old", [new("good", 1)], 10);
        Assert.Equal("done", good.GetProperty("Kind").GetString());
        var original = File.ReadAllBytes(Path.Combine(root, "old", "manifest.json"));
        var bad = await Run(api, "failed", [new("五百米后，左转", 2), new("右转", 1)], 5);
        Assert.Equal("error", bad.GetProperty("Kind").GetString());
        Assert.Equal("budget", bad.GetProperty("Code").GetString());
        Assert.Equal(0, bad.GetProperty("IssuedUnits").GetInt64());
        Assert.Equal(new[] { "good" }, spoken);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(root, "old", "manifest.json")));
        Assert.False(Directory.Exists(Path.Combine(root, "failed")));
    }

    [Fact]
    public async Task KeepsForeignPlaceNamesAndGroupedNumbersIntactAtNaturalBreaks()
    {
        const string name = "在 St. Louis 的 1,000 至 2，000 号出口，", turn = "向右转。";
        await using var api = await Api(_ => 1);
        var reply = await Run(api, "names", [new(name + turn, 2)], 50);
        Assert.Equal("done", reply.GetProperty("Kind").GetString());
        Assert.Equal(new[] { name + turn }, spoken);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
