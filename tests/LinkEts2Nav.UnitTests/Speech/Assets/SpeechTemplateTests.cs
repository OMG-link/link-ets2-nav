extern alias SpeechTool;

using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task MissingFixedReferencesAreSynthesizedAroundARecordedName()
    {
        var company = new Wire.SpeechValues.CompanyName("Tree-ET");
        var cue = Wire.SpeechTemplates.NamedDestinationNearby.Instance.Create(company);
        string folder = Path.Combine(root, "pack"), cache = Path.Combine(root, "cache");
        await Build(folder, [company.AudioKey], 42);
        Directory.CreateDirectory(cache);
        string local = Path.Combine(cache, "local.wav");
        PcmAudio.Write(local, [1, 0]);
        var requests = new List<string>();
        var pack = new SpeechPack(folder, cache);
        var audio = pack.Render(cue, text =>
        {
            requests.Add(text);
            return (local, false);
        }, preparedOnly: false, canSpeak: _ => false);
        Assert.Equal(Wire.SpeechAudioSource.Hybrid, audio.Source);
        Assert.Equal(cue.Text, audio.SpokenText);
        Assert.Contains((byte)42, PcmAudio.Read(audio.Path));
        Assert.NotEmpty(requests);
        Assert.All(requests, text => Assert.DoesNotContain("Tree-ET", text));
    }

    [Fact]
    public async Task NamedPreparationRejectsSynchronouslyButAnExactRecordingCanWin()
    {
        var cue = Core.SpeechTemplates.NamedDestinationNearby.Instance.Create(new Core.SpeechValues.CompanyName("Tree-ET"));
        string folder = Path.Combine(root, "pack");
        await Build(folder, ["other"], 1);
        var settings = new Runtime.SpeechPackSettings(root);
        await using (var speech = new Runtime.ReloadableSpeech(new() { PackDirectory = folder, PreparedSpeechOnly = true }, settings))
        {
            var error = Record.Exception(() => { _ = speech.PrepareAsync(cue, Token); });
            Assert.Equal(Runtime.SpeechUnavailableReason.NameUnavailable, Assert.IsType<Runtime.SpeechUnavailableException>(error).Reason);
            await Build(folder, [cue.Text], 2);
            await settings.SaveAsync(folder, Token);
        }
        await using var restarted = new Runtime.ReloadableSpeech(new()
        {
            PackDirectory = folder, PreparedSpeechOnly = true, WorkerPath = typeof(SpeechPack).Assembly.Location,
            CacheDirectory = Path.Combine(root, "cache")
        }, settings);
        Assert.Equal(Core.SpeechAudioSource.Recording, (await restarted.PrepareAsync(cue, Token)).Source);
    }

    [Fact]
    public async Task CachePublicationRetriesAWindowsReaderConflict()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The sharing violation is Windows-specific.");
        string destination = Path.Combine(root, "old.wav"), source = Path.Combine(root, "new.wav");
        await File.WriteAllTextAsync(destination, "old", Token);
        await File.WriteAllTextAsync(source, "new", Token);
        Task replacement;
        using (var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(Record.Exception(() => File.Move(source, destination, overwrite: true))
                is IOException or UnauthorizedAccessException);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            replacement = Task.Run(() =>
            {
                started.SetResult();
                KokoroSynthesis.PublishCacheFile(source, destination);
            }, Token);
            await started.Task.WaitAsync(Token);
            await Task.Delay(45, Token);
            Assert.False(replacement.IsCompleted);
        }
        await replacement.WaitAsync(Token);
        Assert.Equal("new", await File.ReadAllTextAsync(destination, Token));
    }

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
        Assert.Equal(expected.TrimEnd('。'), toll.Template.Render(parts));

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
        Assert.False(pack.CanSpeakName(value, text => { checkedText = text; return false; }));
        Assert.Equal(value.Text, checkedText);
        Assert.True(pack.CanSpeakName(value, text => text == value.Text));
        await Build(packFolder, [value.AudioKey], 2);
        Assert.True(pack.CanSpeakName(value, _ => throw new InvalidOperationException()));
        await Build(packFolder, [cue.Text], 3);
        Assert.Equal(Wire.SpeechAudioSource.Recording,
            pack.Render(cue, _ => throw new InvalidOperationException(), true).Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedTemplatesRoundTripAndPreferRecordingsAtEveryDepth(bool legacyFlag)
    {
        var left = Wire.SpeechTemplates.Action.Instance.Create(Wire.Spoken.Left.Instance);
        var company = new Wire.SpeechValues.CompanyName("Tree-ET");
        var right = Wire.SpeechTemplates.NamedDestination.Instance.Create(company);
        var distance = new Wire.SpeechValues.MeterDistance("四十");
        var then = Wire.SpeechTemplates.Transition.Instance.Create(left.Content!.Template!.AsPart(), distance, right.Content!.Template!.AsPart());
        Wire.SpeechUtterance Wrap(Wire.SpeechUtterance cue) => Wire.NavigationSpeechTemplates.TwoClauses.Instance.Create(
            cue.Content!.Template!.AsPart(), Wire.Spoken.LookAround.Instance);
        var outer = Wrap(Wrap(then));
        var transferred = JsonSerializer.Deserialize<Wire.SpeechUtterance>(JsonSerializer.Serialize(outer))!;
        Assert.Equal(outer, transferred);
        Assert.DoesNotContain(transferred.Text, text => text == '。');
        Assert.Contains(transferred.Content!.Template!.Descendants(), part => part is Wire.SpeechValues.CompanyName { Value: "Tree-ET" });
        var heat = TemplateSpeechJobs.Dynamic(transferred.Text, transferred.Content.Template).Select(job => job.Key).ToArray();
        Assert.Equal(transferred.Text, heat[0]);
        Assert.Contains(then.Text, heat);
        Assert.Contains(company.AudioKey, heat);
        Assert.Contains(Wire.Spoken.ThenSeparator.Instance.AudioKey, heat);

        var folder = Path.Combine(root, "nested");
        var pack = new SpeechPack(folder, Path.Combine(root, "nested-cache"));
        (string Path, bool CacheHit) Forbidden(string text) => throw new InvalidOperationException(text);
        async Task WriteRecordings(string[] keys, byte sample)
        {
            await Build(folder, keys, sample);
            if (!legacyFlag) return;
            string path = Path.Combine(folder, "manifest.json");
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path, Token))!;
            foreach (var entry in manifest["Entries"]!.AsArray()) entry!["ExactOnly"] = true;
            await File.WriteAllTextAsync(path, manifest.ToJsonString(), Token);
        }

        await WriteRecordings([transferred.Text], 1);
        Assert.Equal(Wire.SpeechAudioSource.Recording, pack.Render(transferred, Forbidden, true).Source);
        var reused = await SpeechPackBuilder.BuildAsync(folder, "test", "voice", [transferred.Text],
            (text, _) => throw new InvalidOperationException(text), cancellationToken: Token);
        Assert.Equal(transferred.Text, Assert.Single(reused.Entries).Text);
        await WriteRecordings([then.Text, Wire.Spoken.LookAround.Instance.AudioKey], 2);
        var nested = PcmAudio.Read(pack.Render(transferred, Forbidden, true).Path);
        Assert.Equal(6 + 96 * SpeechPack.TemplateCommaMilliseconds, nested.Length);
        await WriteRecordings([left.Text, Wire.Spoken.Arrive.Instance.AudioKey, company.AudioKey, distance.AudioKey,
            Wire.Spoken.ThenSeparator.Instance.AudioKey, Wire.Spoken.LookAround.Instance.AudioKey], 3);
        var fragments = PcmAudio.Read(pack.Render(transferred, Forbidden, true).Path);
        Assert.Equal(14 + 144 * SpeechPack.TemplateCommaMilliseconds, fragments.Length);

        var twice = Wire.SpeechTemplates.Transition.Instance.Create(left.Content.Template.AsPart(), distance, left.Content.Template.AsPart());
        var repeated = TemplateSpeechJobs.Dynamic(twice.Text, twice.Content!.Template!).Select(job => job.Key).ToArray();
        Assert.Equal(2, repeated.Count(key => key == left.Text));
        Assert.Equal(2, repeated.Count(key => key == Wire.Spoken.Left.Instance.AudioKey));
        var separator = TemplateSpeechJobs.Catalog().Single(job => job.Key == Wire.Spoken.ThenSeparator.Instance.AudioKey);
        var planner = new V1SpeechGeneration(1, 1000, root, "test", "voice", true, [separator],
            target: PackGenerationTarget.Empty(), templateMode: true);
        planner.AddTemplateBatch(new(100, [new(twice.Text, twice.Content.Template!, 3)]), Token);
        var selection = planner.Report().Selection;
        Assert.Equal(separator.Key, selection[0].Job.Key);
        Assert.Equal(3, selection[0].Heat);
        Assert.Equal(6, Assert.Single(selection, entry => entry.Job.Key == left.Text).Heat);
        Assert.Equal(selection.Skip(1).Select(entry => entry.Heat).OrderDescending(), selection.Skip(1).Select(entry => entry.Heat));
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
    public async Task ReplayCommandScoresTheTemplateSelectedBeforePlayback()
    {
        string model = Environment.GetEnvironmentVariable("ETS2NAV_TEST_KOKORO_MODEL") ?? "";
        Assert.SkipUnless(Directory.Exists(model), "Set ETS2NAV_TEST_KOKORO_MODEL to a local Kokoro model directory.");

        const string recorded = "右转。", assembled = "重新规划路线。", cached = "请注意前方道路。";
        const string generic = "两百米后，到达目的地";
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
        await using var queue = new Runtime.SpeechPreparationCache(navigation, _ => { });
        Assert.False(local.CanSpeak(new Core.SpeechValues.CompanyName("qzxvv").Text));
        var selected = NavigationAudioWording.Bind(generic);
        Assert.Equal(generic, (await navigation.PrepareAsync(selected, Token)).SpokenText);
        using var report = await Replay(
            (recorded, null), (assembled, null), (hybrid.Text, hybrid.Content), (cached, null),
            (selected.Text, selected.Content), (hybrid.Text, hybrid.Content));
        var replay = report.RootElement;
        Assert.Equal(6, replay.GetProperty("total").GetInt32());
        var counts = replay.GetProperty("counts");
        Assert.Equal(4, counts.EnumerateObject().Count());
        Assert.Equal(2, counts.GetProperty("recording").GetInt32());
        Assert.Equal(3, counts.GetProperty("assembly").GetInt32());
        Assert.Equal(1, counts.GetProperty("tts").GetInt32());
        Assert.Equal(0, counts.GetProperty("failure").GetInt32());
        var rows = replay.GetProperty("played").EnumerateArray().ToArray();
        Assert.Equal(new[] { "recording", "assembly", "assembly", "tts", "recording", "assembly" },
            rows.Select(row => row.GetProperty("category").GetString()));
        Assert.Equal(generic, rows[4].GetProperty("original").GetProperty("Text").GetString());
        Assert.All(rows, row =>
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
