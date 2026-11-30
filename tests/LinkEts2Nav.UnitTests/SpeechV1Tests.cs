using System.Text.Json;
using LinkEts2Nav.Speech;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.UnitTests;

public sealed class SpeechV1Tests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("speech-v1-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void BatchesDoubleAndBothDynamicClipsAndWholeTextAccumulate()
    {
        const string text = "全程三百米，大约需要一分钟。";
        var fixedWhole = new V1SpeechJob("固定全文。", "固定全文。", null);
        var fixedPart = Fragment("fixed", "大约", text);
        var first = Fragment("distance", "全程三百米，", text);
        var second = Fragment("time", "需要一分钟。", text);
        var costs = new Dictionary<string, long> { [fixedWhole.Text] = 1, [text] = 3 };
        var planner = new V1SpeechGeneration(47, 4, root, costs, [fixedWhole, fixedPart]);

        for (int i = 1; i <= 700; i++)
        {
            if (i is 1 or 101 or 301) planner.AddCue(text, [first, fixedPart, second]);
            planner.AddCue(fixedWhole.Text, [Fragment("unexpected", "固定", fixedWhole.Text)]);
            int target = planner.CompleteRoute();
            if (i == 100) Assert.Equal(300, target);
            if (i == 300) Assert.Equal(700, target);
            if (i == 700) Assert.Equal(700, target);
        }

        var report = planner.Report();
        Assert.Equal(47, report.Seed);
        Assert.Equal(new[] { 100, 200, 400 }, report.Batches.Select(batch => batch.Routes));
        Assert.Equal(new long?[] { 1, 2, 3 }, report.Batches.Select(batch => batch.MinimumHeat));
        Assert.Equal(new[] { fixedWhole.Key, fixedPart.Key, first.Key, second.Key, text }, report.Selection.Select(row => row.Job.Key));
        Assert.Equal(new long[] { 0, 0, 3, 3, 3 }, report.Selection.Select(row => row.Heat));
        Assert.Equal(new long[] { 1, 3, 0, 0, 0 }, report.Selection.Select(row => row.Tokens));
    }

    [Fact]
    public void InsufficientBudgetAtHeadAbandonsTheRemainingBudget()
    {
        const string large = "热度更高。", small = "便宜。", carrier = "真正的完整载体。";
        var fixedWhole = new V1SpeechJob("固定。", "固定。", null);
        var fixedPart = Fragment("prefix", "真正", carrier);
        var planner = new V1SpeechGeneration(2, 5, root,
            new Dictionary<string, long> { [fixedWhole.Text] = 1, [carrier] = 2, [large] = 3, [small] = 1 }, [fixedWhole, fixedPart]);
        planner.AddCue(large, []);
        planner.AddCue(large, []);
        planner.AddCue(small, []);
        for (int route = 0; route < 100; route++) Assert.Equal(100, planner.CompleteRoute());
        var plan = planner.Report();
        Assert.Equal(new[] { fixedWhole.Key, fixedPart.Key }, plan.Selection.Select(row => row.Job.Key));
        Assert.Equal(0, Assert.Single(plan.Batches).DynamicCount);
    }

    [Fact]
    public async Task CompleteWordingsThenCompatibleClipsThenRegisteredFallbackThenLocalOrTone()
    {
        const string generic = "即将进入城区，请注意减速慢行。";
        var names = new NamedSpeech("即将进入", "Oslo", "城区，请注意减速慢行。", generic) { AllowRecordedFallback = true };
        var named = new SpeechUtterance(names.Prefix + names.First + names.Suffix, new(Names: names));
        var numeric = new SpeechUtterance("五十米后，进入Oslo城区，请注意减速慢行。",
            new(Names: names with { Prefix = "五十米后，进入" }));
        var keys = SpeechFragmentPlan.Resolve(named).Select(part => part.Key).ToArray();
        string path = Path.Combine(root, "pack"), fragmentPath = Path.Combine(path, "Navigation");
        await Build(path, [generic, named.Text], 1);
        await Build(fragmentPath, keys, 2);
        var pack = new SpeechPack(path, Path.Combine(root, "cache"));

        (string Path, bool CacheHit) Unexpected(string value) => throw new InvalidOperationException(value);
        Assert.Equal(SpeechAudioSource.Recording, pack.Render(named, Unexpected, true).Source);

        await Build(path, [generic], 1);
        var fragments = pack.Render(named, Unexpected, true);
        Assert.Equal(SpeechAudioSource.RecordedFragments, fragments.Source);
        Assert.Equal(new byte[] { 2, 0, 2, 0, 2, 0 }, PcmAudio.Read(fragments.Path));

        await Build(fragmentPath, keys.Skip(1).Append("v1/city-first-ending/即将进入"), 2);
        var fallback = pack.Render(named, Unexpected, true);
        Assert.Equal(SpeechAudioSource.RecordedFallback, fallback.Source);
        Assert.Equal(generic, fallback.SpokenText);
        Assert.Equal(new byte[] { 1, 0 }, PcmAudio.Read(fallback.Path));

        var generated = pack.Render(numeric, value => { Assert.Equal(numeric.Text, value); return ("dynamic.wav", false); }, false);
        Assert.Equal(SpeechAudioSource.LocalSynthesis, generated.Source);
        Assert.Throws<PreparedSpeechUnavailableException>(() => pack.Render(numeric, Unexpected, true));
    }

    [Fact]
    public async Task TimedCarrierIsGeneratedOnceAndReusedOnlyAfterValidation()
    {
        const string carrier = "甲乙";
        var first = Fragment("v1/test-first/甲", "甲", carrier);
        var second = Fragment("v1/test-end/乙", "乙", carrier);
        V1SpeechGeneration Plan()
        {
            var planner = new V1SpeechGeneration(5, 4, root,
                new Dictionary<string, long> { [carrier] = 4, ["预算以外。"] = 5 }, [first, second]);
            planner.AddCue("预算以外。", []);
            for (int i = 0; i < 100; i++) planner.CompleteRoute();
            return planner;
        }
        int requests = 0;
        var pcm = new byte[96];
        pcm[0] = 1;
        pcm[48] = 2;
        using var alignment = JsonDocument.Parse("""
            {"type":"sentence-end","original_text":"甲乙","sentence":{"index":0,"words":[
              {"begin_index":0,"end_index":1,"text":"甲","begin_time":0,"end_time":1},
              {"begin_index":1,"end_index":2,"text":"乙","begin_time":1,"end_time":2}
            ]}}
            """);
        Task<V1SpeechGeneration.Carrier> Synthesize(string text, bool timed, Action charge, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests++;
            charge();
            Assert.Equal(carrier, text);
            Assert.True(timed);
            return Task.FromResult(new V1SpeechGeneration.Carrier(pcm,
                new(1, carrier, SpeechPack.Hash(pcm), [new(alignment.RootElement.Clone(), 48)])));
        }

        string output = Path.Combine(root, "pack");
        var firstPlan = Plan();
        await firstPlan.GenerateAsync(output, Synthesize, Token);
        Assert.Equal(1, requests);
        Assert.Equal(4, firstPlan.Report().SpentTokens);
        Assert.Equal(pcm[..48], PcmAudio.Read(Path.Combine(output, "Navigation", SpeechPack.FileName(first.Key))));
        Assert.Equal(pcm[48..], PcmAudio.Read(Path.Combine(output, "Navigation", SpeechPack.FileName(second.Key))));
        Assert.True(File.Exists(Path.Combine(output, "context-provenance.json")));

        var reuse = Plan();
        await reuse.GenerateAsync(Path.Combine(root, "reused"), Synthesize, Token);
        Assert.Equal(1, requests);
        Assert.Equal(0, reuse.Report().SpentTokens);
    }

    private static async Task Build(string directory, IEnumerable<string> texts, byte sample)
        => await SpeechPackBuilder.BuildAsync(directory, "model", "voice", texts,
            (_, _) => Task.FromResult(new byte[] { sample, 0 }), cancellationToken: Token);

    private static V1SpeechJob Fragment(string key, string text, string carrier)
    {
        int start = carrier.IndexOf(text, StringComparison.Ordinal);
        return new(key, text, new(text, carrier, ["三百"], start, start + text.Length));
    }

    public void Dispose() => Directory.Delete(root, true);
}
