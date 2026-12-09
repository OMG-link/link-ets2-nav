extern alias SpeechTool;

using System.Text.Json;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Speech;
using Core = LinkEts2Nav.Core;
using Runtime = LinkEts2Nav.Runtime;
using Wire = SpeechTool::LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "SpeechAssets")]
public sealed class SpeechTemplateTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("nav-templates-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void BothCatalogsDiscoverTemplatesAndFixedTextInTheSameOrder()
    {
        Assert.Equal(Core.SpeechCatalog.Templates.Select(t => (t.Id, t.Example)),
            Wire.SpeechCatalog.Templates.Select(t => (t.Id, t.Example)));
        Assert.Equal(Core.SpeechCatalog.FixedTexts.Select(p => (p.Id, p.Text)),
            Wire.SpeechCatalog.FixedTexts.Select(p => (p.Id, p.Text)));
        Assert.Contains(Wire.SpeechCatalog.Templates, t => t.Id == "GreenLight");
        Assert.Contains(Wire.SpeechCatalog.FixedTexts, p => p.Id == "GreenLight");
    }

    [Fact]
    public void RouteProducersPreserveNamesDistancesAndFullOrdinalLists()
    {
        var lane = NavigationAudioWording.Bind("走右侧第一、第三车道。");
        var ordinal = Assert.IsAssignableFrom<Core.VariableSpeech>(Assert.Single(lane.Content!.Template!.Resolve()));
        Assert.Equal("第一、第三", ordinal.Value);
        var cruise = NavigationAudioWording.Bind(Core.NavigationPrompts.Continue(4500));
        Assert.Contains(cruise.Content!.Template!.Resolve(), part => part.Text == "四点五公里");

        const string text = "两百米后，到达IKEA货场。";
        var legacy = Core.NamedSpeechWording.Bind(text, "到达", "IKEA", "货场", "到达目的地");
        var destination = NavigationAudioWording.Bind(text, legacy);
        Assert.Contains(destination.Content!.Template!.Resolve(), part => part.Text == "IKEA货场");
        var generic = destination.Content.TemplateFallback!;
        Assert.Equal("两百米后，到达目的地。", generic.Template.Render(generic.Resolve()));
    }

    [Theory]
    [InlineData(0, "到达收费站。")]
    [InlineData(200, "两百米后，到达收费站。")]
    [InlineData(1000, "一公里后，到达收费站。")]
    public void TollAnnouncementsUseTheSameTemplateAsTurns(int meters, string expected)
    {
        Core.SpeechTemplateUse TemplateFor(Core.ManeuverKind kind) => NavigationAudioWording.Bind(
            meters == 0 ? Core.NavigationPrompts.Execute(kind) : Core.NavigationPrompts.AtDistance(kind, meters))
            .Content!.Template!;

        var toll = TemplateFor(Core.ManeuverKind.ApproachTollGate);
        Assert.Same(TemplateFor(Core.ManeuverKind.TurnLeft).Template, toll.Template);
        Assert.True(toll.Template.Variable[^1]);
        var parts = toll.Resolve();
        Assert.Same(Core.Spoken.Toll.Instance, parts[^1]);
        Assert.Equal(expected, toll.Template.Render(parts));

        var recorded = Assert.Single(TemplateSpeechJobs.Catalog(), job => job.Text.Contains("收费站", StringComparison.Ordinal));
        Assert.Equal(Wire.Spoken.Toll.Instance.AudioKey, recorded.Key);
        Assert.Equal("到达收费站", recorded.Input);
        Assert.Null(recorded.Fragment);
    }

    [Fact]
    public async Task BothSamplingPathsSendTheSameFirstRequestWithNonemptyHeat()
    {
        var catalog = TemplateSpeechJobs.Catalog().ToArray();
        var first = catalog[0];
        long budget = SpeechBudgetUnits.Count(first.Input);
        V1SpeechGeneration Planner() => new(47, budget, root, "test", "voice", true, catalog,
            target: PackGenerationTarget.Empty(), templateMode: true);
        var speech = Wire.SpeechTemplates.ActionAtDistance.Instance.Create(new Wire.SpeechValues.MeterAdvance("两百"),
            Wire.Spoken.Left.Instance);
        var use = speech.Content!.Template!;
        var cli = Planner();
        for (int route = 0; route < 100; route++)
        {
            cli.AddTemplateCue(speech.Text, use);
            cli.CompleteTemplateRoute(Token);
        }
        var settings = Planner();
        settings.AddTemplateBatch(new(100, [new(speech.Text, use, 100)]), Token);
        Assert.True(cli.SamplingFinished);
        Assert.True(settings.SamplingFinished);
        Assert.Equal(first.Input, Assert.Single(cli.Report().Selection).Job.Input);
        async Task<string> Issue(V1SpeechGeneration planner, string directory)
        {
            var requests = new List<string>();
            await planner.GenerateAsync(Path.Combine(root, directory), (input, cut, charge, _) =>
            {
                Assert.False(cut);
                charge();
                requests.Add(input);
                return Task.FromResult(new V1SpeechGeneration.Carrier([1, 0], null));
            }, Token);
            return Assert.Single(requests);
        }
        Assert.Equal(first.Input, await Issue(cli, "cli"));
        Assert.Equal(first.Input, await Issue(settings, "settings"));
    }

    [Fact]
    public async Task ImmutableOccurrencesHaveTheirOwnCarriersAndProofWithoutCommaSilence()
    {
        var jobs = TemplateSpeechJobs.Catalog()
            .Where(job => job.CarrierGroup is "ContinueKilometers" or "ContinueMeters").ToArray();
        Assert.Equal(4, jobs.Length);
        Assert.Equal(4, jobs.Select(job => job.Key).Distinct().Count());
        var planner = new V1SpeechGeneration(1, 100, root, "test", "voice", true, jobs,
            target: PackGenerationTarget.Empty(), templateMode: true);
        var spoken = Wire.SpeechTemplates.RightOrdinalLane.Instance.Create(new Wire.SpeechValues.LaneFromRight("第一、第三"));
        planner.AddTemplateBatch(new(100, [new(spoken.Text, spoken.Content!.Template!, 4)]), Token);
        int requests = 0;
        string output = Path.Combine(root, "generated");
        await planner.GenerateAsync(output, (source, cut, charge, _) =>
        {
            charge();
            requests++;
            if (!cut) return Task.FromResult(new V1SpeechGeneration.Carrier([10, 0], null));
            var words = source.Select((character, index) => new
            {
                text = character.ToString(), begin_time = index * 2, end_time = index * 2 + 1
            }).Where(word => word.text != "，" && word.text != "。").ToArray();
            var alignment = JsonSerializer.SerializeToElement(new
            {
                type = "sentence-end", original_text = source, sentence = new { index = 0, words }
            });
            var samples = new byte[source.Length * 96];
            for (int i = 0; i < samples.Length; i += 2) samples[i] = (byte)requests;
            return Task.FromResult(new V1SpeechGeneration.Carrier(samples,
                new(1, source, SpeechPack.Hash(samples), [new(alignment, samples.Length / 2)])));
        }, Token);
        Assert.Equal(4, requests);
        var proofs = JsonSerializer.Deserialize<ContextClipProvenance[]>(File.ReadAllText(Path.Combine(output, "context-provenance.json")))!;
        Assert.Equal(4, proofs.Length);
        var currentRoad = proofs.Where(p => p.Fragment.Text == "沿当前道路").ToArray();
        Assert.Equal(2, currentRoad.Length);
        Assert.NotEqual(currentRoad[0].RecordingPlanId, currentRoad[1].RecordingPlanId);
        Assert.NotEqual(currentRoad[0].SourcePcmSha256, currentRoad[1].SourcePcmSha256);
        Assert.All(currentRoad, proof => Assert.Equal(9 * 24, proof.Slice.EndSample - proof.Slice.StartSample));
        Assert.DoesNotContain(proofs, proof => proof.Fragment.Text.Contains('，'));
    }

    [Fact]
    public async Task ExactThenWholeTtsThenHybridWithOnePause()
    {
        var cue = Wire.SpeechTemplates.ActionAtDistance.Instance.Create(
            new Wire.SpeechValues.MeterAdvance("两百"), Wire.Spoken.Left.Instance);
        string packFolder = Path.Combine(root, "pack");
        var pack = new SpeechPack(packFolder, Path.Combine(root, "cache"));
        var utterances = new List<string>();
        string local = Path.Combine(root, "local.wav");
        PcmAudio.Write(local, [7, 1]);
        (string, bool) Synthesize(string text) { utterances.Add(text); return (local, false); }

        Assert.Equal(Wire.SpeechAudioSource.LocalSynthesis, pack.Render(cue, Synthesize, false).Source);
        Assert.Equal(cue.Text, Assert.Single(utterances));
        utterances.Clear();

        await Build(packFolder, [Wire.Spoken.Left.Instance.AudioKey], 9);
        var hybrid = pack.Render(cue, Synthesize, false);
        Assert.Equal(Wire.SpeechAudioSource.Hybrid, hybrid.Source);
        Assert.Equal("两百米后", Assert.Single(utterances));
        var pcm = PcmAudio.Read(hybrid.Path);
        Assert.Equal(4 + 48 * SpeechPack.TemplateCommaMilliseconds, pcm.Length);
        Assert.Equal(7, pcm[0]);
        Assert.Equal(9, pcm[^2]);
        Assert.All(pcm[2..^2], sample => Assert.Equal(0, sample));

        utterances.Clear();
        var left = Wire.SpeechTemplates.Action.Instance.Create(Wire.Spoken.Left.Instance);
        Assert.Equal(new byte[] { 9, 1 }, PcmAudio.Read(pack.Render(left, Synthesize, false).Path));

        var following = new Wire.SpeechValues.ThenMeters("五十");
        var combined = Wire.SpeechTemplates.ActionThen.Instance.Create(Wire.Spoken.Left.Instance, following, Wire.Spoken.Right.Instance);
        await Build(packFolder, [Wire.Spoken.Left.Instance.AudioKey, Wire.Spoken.Right.Instance.AudioKey, following.AudioKey], 9);
        byte[] linked = PcmAudio.Read(pack.Render(combined, Synthesize, false).Path);
        Assert.Equal(PcmAudio.Read(pack.Render(left, Synthesize, false).Path), linked[..2]);
        Assert.Equal(6 + 48 * SpeechPack.TemplateCommaMilliseconds, linked.Length);

        await Build(packFolder, [cue.Text], 12);
        Assert.Equal(Wire.SpeechAudioSource.Recording, pack.Render(cue, Synthesize, false).Source);
        Assert.Empty(utterances);
    }

    [Fact]
    public async Task NamesQueryUsesWholeAndFullNameBeforeConsultingTheEngine()
    {
        var value = new Wire.SpeechValues.CityName("巴黎");
        var cue = Wire.SpeechTemplates.NamedCitySoon.Instance.Create(value);
        string packFolder = Path.Combine(root, "pack");
        var pack = new SpeechPack(packFolder, Path.Combine(root, "cache"));
        string? checkedText = null;
        (string Path, bool CacheHit) Local(string text) => ("local.wav", false);
        Assert.Throws<SpeechNameUnavailableException>(() =>
            pack.Render(cue, Local, false, canSpeak: text => { checkedText = text; return false; }));
        Assert.Equal("巴黎城区", checkedText);
        Assert.Equal(Wire.SpeechAudioSource.LocalSynthesis,
            pack.Render(cue, Local, false, canSpeak: text => text == value.Text).Source);
        await Build(packFolder, [value.AudioKey], 2);
        Assert.Equal(Wire.SpeechAudioSource.LocalSynthesis,
            pack.Render(cue, Local, false, canSpeak: _ => throw new InvalidOperationException()).Source);
        await Build(packFolder, [cue.Text], 3);
        Assert.Equal(Wire.SpeechAudioSource.Recording,
            pack.Render(cue, Local, false, canSpeak: _ => throw new InvalidOperationException()).Source);
    }

    [Fact]
    public async Task RuntimeSelectsTheUnnamedTemplateWithTheOriginalDistanceWhenNameIsUnavailable()
    {
        const string text = "两百米后，到达IKEA货场。";
        const string fallback = "两百米后，到达目的地。";
        var cue = NavigationAudioWording.Bind(text, Core.NamedSpeechWording.Bind(text, "到达", "IKEA", "货场", "到达目的地"));
        string folder = Path.Combine(root, "runtime-pack");
        await Build(folder, [fallback, text], 4);
        var options = new Runtime.SpeechOptions
        {
            PreparedSpeechOnly = true,
            WorkerPath = typeof(SpeechPack).Assembly.Location,
            CacheDirectory = Path.Combine(root, "runtime-cache"),
            PackDirectory = folder
        };
        await using var process = new Runtime.KokoroSpeechProcess(options);
        Assert.Equal(text, (await process.PrepareAsync(cue, Token)).SpokenText);
        await Build(folder, [fallback], 5);
        Assert.Equal(fallback, (await process.PrepareAsync(cue, Token)).SpokenText);
    }

    [Fact]
    public void KokoroChecksTheWholeNameAndLetsAnExistingCacheEntryWin()
    {
        string model = Environment.GetEnvironmentVariable("ETS2NAV_TEST_KOKORO_MODEL") ?? "";
        Assert.SkipUnless(Directory.Exists(model), "Set ETS2NAV_TEST_KOKORO_MODEL to a local Kokoro model directory.");
        string deepCache = Path.Combine(root, new string('a', 128), new string('b', 80));
        using var engine = new KokoroSynthesis(new(model, deepCache, "zf_067", 1, null));
        Assert.True(engine.CanSpeak("到达Paris货场"));
        const string unsupported = "到达qzxvv货场";
        Assert.False(engine.CanSpeak(unsupported));
        var existing = engine.Generate(unsupported);
        Assert.NotNull(engine.FindCached(unsupported));
        Assert.True(engine.CanSpeak(unsupported));
        Assert.True(File.Exists(existing.Path));
    }

    [Fact]
    public async Task ReplayCommandScoresEachOriginalCueAndSharesTheYardNameCheckWithNavigation()
    {
        string model = Environment.GetEnvironmentVariable("ETS2NAV_TEST_KOKORO_MODEL") ?? "";
        Assert.SkipUnless(Directory.Exists(model), "Set ETS2NAV_TEST_KOKORO_MODEL to a local Kokoro model directory.");

        const string recorded = "右转。", assembled = "重新规划路线。", cached = "请注意前方道路。";
        const string generic = "两百米后，到达目的地。";
        var hybrid = Wire.SpeechTemplates.ActionAtDistance.Instance.Create(
            new Wire.SpeechValues.MeterAdvance("两百五十"), Wire.Spoken.Left.Instance);
        var yard = Core.SpeechTemplates.NamedDestination.Instance.Create(new Core.SpeechValues.CompanyName("qzxvv"));
        var named = NavigationAudioWording.Bind("两百米后，" + yard.Text,
            Core.NamedSpeechWording.Bind("两百米后，" + yard.Text, "到达", "qzxvv", "货场", "到达目的地"));
        string pack = Path.Combine(root, "pack"), cache = Path.Combine(root, "cache");
        var manifest = await SpeechPackBuilder.BuildAsync(pack, "test", "voice",
            [recorded, assembled, generic, Wire.Spoken.Left.Instance.AudioKey],
            (_, _) => Task.FromResult(new byte[] { 9, 1 }), cancellationToken: Token);
        string manifestFile = Path.Combine(pack, "manifest.json");
        await SaveManifest(manifest);
        using var local = new KokoroSynthesis(new(model, cache, "zf_067", 2, pack));
        Assert.False(local.CanSpeak("qzxvv货场"));
        var generated = local.Generate(cached);
        Assert.Equal(generated.Path, local.FindCached(cached));

        var navigation = new Runtime.KokoroSpeechProcess(new()
        {
            ModelDirectory = model, WorkerPath = typeof(SpeechPack).Assembly.Location, CacheDirectory = cache, PackDirectory = pack
        });
        await using var queue = new Runtime.SpeechAnnouncementQueue(navigation, _ => { });
        Assert.Equal(generic, (await navigation.PrepareAsync(named, Token)).SpokenText);
        using var report = await Replay(
            (recorded, null), (assembled, null), (hybrid.Text, hybrid.Content), (cached, null),
            (named.Text, named.Content), (hybrid.Text, hybrid.Content));
        var replay = report.RootElement;
        Assert.Equal(6, replay.GetProperty("total").GetInt32());
        var counts = replay.GetProperty("counts");
        Assert.Equal(4, counts.EnumerateObject().Count());
        Assert.Equal(1, counts.GetProperty("recording").GetInt32());
        Assert.Equal(3, counts.GetProperty("assembly").GetInt32());
        Assert.Equal(1, counts.GetProperty("tts").GetInt32());
        Assert.Equal(1, counts.GetProperty("failure").GetInt32());
        var rows = replay.GetProperty("played").EnumerateArray().ToArray();
        Assert.Equal(new[] { "recording", "assembly", "assembly", "tts", "failure", "assembly" },
            rows.Select(row => row.GetProperty("category").GetString()));
        Assert.Equal("NameUnavailable", rows[4].GetProperty("failureReason").GetString());
        Assert.False(rows[4].GetProperty("playable").GetBoolean());
        Assert.Equal(named.Text, rows[4].GetProperty("original").GetProperty("Text").GetString());
        Assert.All(rows.Where((_, i) => i != 4), row =>
        {
            Assert.True(row.GetProperty("playable").GetBoolean());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("failureReason").ValueKind);
        });

        string file = SpeechPack.FileName(named.Text);
        string wav = Path.Combine(pack, file);
        PcmAudio.Write(wav, [7, 1]);
        await SaveManifest(manifest with { Entries = [.. manifest.Entries, new(named.Text, file, SpeechPack.Hash(File.ReadAllBytes(wav)))] });
        queue.ReplacePreparedAudio(new Dictionary<string, string> { [named.Text] = wav }, () => { });
        Assert.Null(queue.GetResult(named).Audio);
        var ready = new TaskCompletionSource<Runtime.PreparedSpeechAudio>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.CacheChanged += () =>
        {
            if (queue.GetResult(named).Audio is { } audio) ready.TrySetResult(audio);
        };
        queue.UpdateRequests("test", [new("yard", named, true, 0, null, 0)]);
        var spoken = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal(named.Text, spoken.SpokenText);
        Assert.Equal(Core.SpeechAudioSource.Recording, spoken.Source);
        Assert.NotEqual(wav, spoken.File);
        using var namedReport = await Replay((named.Text, named.Content));
        var namedRow = namedReport.RootElement.GetProperty("played")[0];
        Assert.True(namedRow.GetProperty("playable").GetBoolean());
        Assert.Equal("recording", namedRow.GetProperty("category").GetString());

        Task SaveManifest(PackManifest source) => File.WriteAllTextAsync(manifestFile, JsonSerializer.Serialize(source with
        {
            Entries = source.Entries.Select(entry => entry with { Composed = entry.Text == assembled }).ToArray()
        }), Token);

        async Task<JsonDocument> Replay(params (string Text, object? Content)[] cues)
        {
            string routes = Path.Combine(root, "routes.json"), output = Path.Combine(root, "report.json");
            var played = cues.Select((cue, index) => new { text = cue.Text, content = cue.Content, triggerId = "cue-" + index });
            await File.WriteAllTextAsync(routes, JsonSerializer.Serialize(new
            {
                seed = 432917, speechRoutes = new[] { new { attempt = 1, played } }
            }), Token);
            var start = Runtime.SpeechWorker.CreateStartInfo(typeof(SpeechPack).Assembly.Location);
            foreach (string argument in new[] { "--replay-speech-v1", "--routes", routes, "--output", output,
                "--model-dir", model, "--pack-dir", pack, "--cache-dir", cache })
                start.ArgumentList.Add(argument);
            using var child = System.Diagnostics.Process.Start(start)!;
            child.StandardInput.Close();
            var errors = child.StandardError.ReadToEndAsync(Token);
            var standardOutput = child.StandardOutput.ReadToEndAsync(Token);
            await child.WaitForExitAsync(Token);
            Assert.True(child.ExitCode == 0, await errors + await standardOutput);
            return JsonDocument.Parse(await File.ReadAllTextAsync(output, Token));
        }
    }

    private static Task Build(string folder, string[] keys, byte sample) => SpeechPackBuilder.BuildAsync(folder,
        "test", "voice", keys, (_, _) => Task.FromResult(new byte[] { sample, 1 }),
        reuseCachedAudio: false, cancellationToken: Token);

    public void Dispose() => Directory.Delete(root, recursive: true);
}
