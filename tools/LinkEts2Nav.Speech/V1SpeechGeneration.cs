using System.Text;
using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

public sealed record V1SpeechJob(string Key, string Text, ContextFragment? Fragment)
{
    public string Input => Fragment?.CarrierText ?? Text;
}
public sealed record V1SpeechBatch(int Routes, int TotalRoutes, long? MinimumHeat, int DynamicCount);
public sealed record V1SpeechSelection(V1SpeechJob Job, long Heat, long Tokens)
{
    public V1RecordingPlan? RecordingPlan { get; init; }
}
public sealed record V1RecordingPlan(string Source, V1SpeechJob[] Targets)
{
    internal string Id => SpeechPack.Hash(JsonSerializer.SerializeToUtf8Bytes(this));
}
public sealed record V1SpeechReport(int Seed, long Budget, string CostBasis, IReadOnlyList<V1SpeechBatch> Batches,
    IReadOnlyList<V1SpeechSelection> Selection, long SpentTokens, long? EstimatedIssuedCost, long? IssuedInputTokens,
    long PlannedCost, IReadOnlyList<V1ServerUsage> ServerUsage)
{
    public string? Failure { get; init; }
    public IReadOnlyList<V1IssuedRequest> IssuedRequests { get; init; } = [];
}
public sealed record V1IssuedRequest(string Input, string? RecordingPlanId, long? InputTokens, long? EstimatedCost);
public sealed record V1ServerUsage(string Input, string? RecordingPlanId, JsonElement Usage);

// A carrier request is the unit of cost, even when it yields several clips.
public sealed class V1SpeechGeneration
{
    internal sealed record Carrier(byte[] Samples, ContextTimestamps? Timestamps);
    private sealed record Candidate(V1SpeechJob Job, long Heat);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string cache;
    private readonly ContextClipCache clipCache;
    private readonly Func<string, CancellationToken, long> tokenCost;
    private readonly Dictionary<string, long> counts = new(StringComparer.Ordinal);
    private readonly List<V1IssuedRequest> issued = [];
    private readonly List<V1ServerUsage> serverUsage = [];
    private readonly bool estimates;
    private readonly Dictionary<string, Candidate> heat = new(StringComparer.Ordinal);
    private readonly HashSet<string> fixedKeys;
    private readonly V1SpeechJob[] fixedJobs;
    private readonly List<V1SpeechBatch> batches = [];
    private readonly int seed;
    private readonly long budget;
    private readonly string costBasis;
    private V1SpeechSelection[] selection = [];
    private int batchSize = 100;
    private int routes;
    private bool finished;
    private long spent;

    public V1SpeechGeneration(int seed, long budget, string cache, IReadOnlyDictionary<string, long>? tokenCosts = null)
        : this(seed, budget, cache, tokenCosts, DefaultFixedJobs()) { }

    public static V1SpeechGeneration WithTokenCounter(int seed, long budget, string cache, Func<string, CancellationToken, long> count)
        => new(seed, budget, cache, count, "on-demand-input-token-counts", DefaultFixedJobs());

    internal V1SpeechGeneration(int seed, long budget, string cache, IReadOnlyDictionary<string, long>? tokenCosts,
        IEnumerable<V1SpeechJob> fixedJobs)
        : this(seed, budget, cache, tokenCosts is null ? (value, _) => Encoding.UTF8.GetByteCount(value) : (value, _) =>
            tokenCosts.TryGetValue(value, out long count) ? count : throw new InvalidDataException("Missing input token count for " + value),
            tokenCosts is null ? "utf-8-byte-estimate" : "provided-input-token-counts", fixedJobs) { }

    internal V1SpeechGeneration(int seed, long budget, string cache, Func<string, CancellationToken, long> count, string basis,
        IEnumerable<V1SpeechJob> fixedJobs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        this.seed = seed;
        this.budget = budget;
        this.cache = Path.Combine(cache, QwenPackGenerator.Model, QwenPackGenerator.Voice);
        clipCache = new(Path.Combine(this.cache, "fragments"), QwenPackGenerator.Model, QwenPackGenerator.Voice);
        tokenCost = count;
        costBasis = basis;
        estimates = basis == "utf-8-byte-estimate";
        this.fixedJobs = fixedJobs.DistinctBy(Key).ToArray();
        fixedKeys = this.fixedJobs.Select(Key).ToHashSet(StringComparer.Ordinal);
    }

    public void AddCue(string text, IEnumerable<V1SpeechJob> parts)
    {
        if (finished) throw new InvalidOperationException("Speech sampling has finished.");
        var whole = Whole(text);
        if (fixedKeys.Contains(Key(whole))) return;
        foreach (var part in parts) Count(part);
        Count(whole);
    }

    private void Count(V1SpeechJob job)
    {
        string key = Key(job);
        if (fixedKeys.Contains(key)) return;
        heat[key] = heat.TryGetValue(key, out var prior)
            ? prior with { Heat = checked(prior.Heat + 1) }
            : new(job, 1);
    }

    public int CompleteRoute(CancellationToken token = default)
    {
        if (finished) throw new InvalidOperationException("Speech sampling has finished.");
        routes++;
        int previous = batches.Count == 0 ? 0 : batches[^1].TotalRoutes;
        if (routes - previous == batchSize)
        {
            var ranked = heat.Values.OrderByDescending(candidate => candidate.Heat);
            selection = Select(fixedJobs.Select(job => new Candidate(job, 0)).Concat(ranked).ToArray(), token);
            var dynamic = selection.Where(item => item.Heat > 0).ToArray();
            long? minimum = dynamic.Length == 0 ? null : dynamic[^1].Heat;
            batches.Add(new(batchSize, routes, minimum, dynamic.Length));
            finished = minimum >= 3 || selection.Length < fixedJobs.Length || (minimum is null && heat.Count > 0);
            if (!finished) batchSize = checked(batchSize * 2);
        }
        return finished ? routes : checked((batches.Count == 0 ? 0 : batches[^1].TotalRoutes) + batchSize);
    }

    private long CountInput(string input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (counts.TryGetValue(input, out long count)) return count;
        count = tokenCost(input, token);
        if (count < 0) throw new InvalidDataException("Negative input token count for " + input);
        counts.Add(input, count);
        return count;
    }

    private V1SpeechSelection[] Select(IReadOnlyList<Candidate> candidates, CancellationToken token)
    {
        // Freeze every known target of a dedicated request before any synthesis. A newly
        // discovered target changes the identity even if the carrier text stays the same.
        var plans = candidates.Select(row => row.Job).Where(job => job.Fragment is not null)
            .GroupBy(job => job.Input, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new V1RecordingPlan(group.Key,
                group.OrderBy(job => job.Key, StringComparer.Ordinal).ToArray()), StringComparer.Ordinal);
        var available = new HashSet<string>(StringComparer.Ordinal);
        var chosen = new List<V1SpeechSelection>();
        long left = budget;
        foreach (var row in candidates)
        {
            var job = row.Job;
            token.ThrowIfCancellationRequested();
            var plan = job.Fragment is null ? null : plans[job.Input];
            string request = RequestKey(job.Input, plan);
            bool cached = available.Contains(request) || (job.Fragment is {} fragment
                ? clipCache.Read(job.Key, fragment) is not null : ReadWhole(job.Input) is not null);
            long cost = cached ? 0 : CountInput(job.Input, token);
            if (cost > left) break;
            left -= cost;
            if (!cached) available.Add(request);
            chosen.Add(new(job, row.Heat, cost) { RecordingPlan = plan });
        }
        return chosen.ToArray();
    }

    private static string RequestKey(string input, V1RecordingPlan? plan) => plan is null ? SpeechPack.FileName(input) : plan.Id;
    private string WholePath(string input) => Path.Combine(cache, SpeechPack.FileName(input));

    private byte[]? ReadWhole(string input)
    {
        string path = WholePath(input);
        try
        {
            string checksum = File.ReadAllText(path + ".sha256");
            using var wav = File.OpenRead(path);
            SpeechPackFormat.Verify(wav, checksum);
            wav.Position = 0;
            return PcmAudio.Read(wav);
        }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return null; }
    }

    public V1SpeechReport Report() => new(seed, budget, costBasis, batches.ToArray(), selection, spent,
        estimates ? spent : null, estimates ? null : spent, selection.Sum(row => row.Tokens), serverUsage.ToArray())
        { IssuedRequests = issued.ToArray() };

    public Task GenerateAsync(string output, string keys, CancellationToken token)
    {
        string? key = null;
        return GenerateAsync(output, async (input, plan, charged, cancel) =>
        {
            key ??= await QwenPackGenerator.ReadKeyAsync(keys);
            cancel.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var events = new List<TimestampOutput>();
            bool timing = plan is not null;
            byte[] pcm = await QwenPackGenerator.GenerateAsync(key, input, timeout.Token, timestamps: timing,
                observeOutput: timing ? (item, samples) => events.Add(new(item, samples)) : null,
                inputSent: charged, observeUsage: usage => serverUsage.Add(new(input, plan?.Id, usage)));
            return new(pcm, timing ? new(1, input, SpeechPack.Hash(pcm), events.ToArray()) : null);
        }, token);
    }

    internal async Task GenerateAsync(string output, Func<string, bool, Action, CancellationToken, Task<Carrier>> synthesize,
        CancellationToken token) => await GenerateAsync(output, (input, plan, charged, cancel) =>
            synthesize(input, plan is not null, charged, cancel), token);

    private async Task GenerateAsync(string output, Func<string, V1RecordingPlan?, Action, CancellationToken, Task<Carrier>> synthesize,
        CancellationToken token)
    {
        if (!finished) throw new InvalidOperationException("Speech sampling has not reached its stopping condition.");
        if (selection.Length == 0) return;
        output = Path.GetFullPath(output);
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("The V1 output must be a new directory.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string stage = output + ".new-" + Guid.NewGuid().ToString("N");
        var whole = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var fragments = new Dictionary<string, ContextClip>(StringComparer.Ordinal);
        var targets = selection.Where(row => row.RecordingPlan is not null).ToLookup(row => row.RecordingPlan!.Id);

        Task<Carrier> Acquire(string input, V1RecordingPlan? plan)
        {
            long cost = CountInput(input, token);
            if (cost > budget - spent) throw new InvalidDataException("The selected input would exceed the remaining budget.");
            return synthesize(input, plan, () =>
            {
                spent += cost;
                issued.Add(new(input, plan?.Id, estimates ? null : cost, estimates ? cost : null));
            }, token);
        }

        async Task FillMissing(V1RecordingPlan plan)
        {
            var missing = new List<V1SpeechJob>();
            foreach (var row in targets[plan.Id])
            {
                token.ThrowIfCancellationRequested();
                var job = row.Job;
                if (fragments.ContainsKey(job.Key)) continue;
                if (clipCache.Read(job.Key, job.Fragment!) is {} cached) fragments.Add(job.Key, cached);
                else missing.Add(job);
            }
            if (missing.Count == 0) return;
            var carrier = await Acquire(plan.Source, plan);
            foreach (var job in missing)
            {
                token.ThrowIfCancellationRequested();
                var clip = clipCache.Cut(job.Key, job.Fragment!, plan.Id, carrier.Samples, carrier.Timestamps);
                token.ThrowIfCancellationRequested();
                clipCache.Save(clip);
                fragments.Add(job.Key, clip);
            }
        }

        try
        {
            foreach (var row in selection)
            {
                token.ThrowIfCancellationRequested();
                var job = row.Job;
                if (row.RecordingPlan is {} plan)
                {
                    if (fragments.ContainsKey(job.Key)) continue;
                    if (clipCache.Read(job.Key, job.Fragment!) is {} cached) fragments.Add(job.Key, cached);
                    else await FillMissing(plan);
                }
                else
                {
                    var samples = ReadWhole(job.Input);
                    if (samples is null)
                    {
                        samples = (await Acquire(job.Input, null)).Samples;
                        token.ThrowIfCancellationRequested();
                        string path = WholePath(job.Input);
                        PcmAudio.Write(path, samples);
                        File.WriteAllText(path + ".sha256", SpeechPackFormat.HashFile(path));
                    }
                    whole.Add(job.Key, samples);
                }
            }

            async Task Build(string directory, Dictionary<string, byte[]> clips)
            {
                if (clips.Count == 0) return;
                await SpeechPackBuilder.BuildAsync(directory, QwenPackGenerator.Model, QwenPackGenerator.Voice, clips.Keys,
                    (text, _) => Task.FromResult(clips[text]), cancellationToken: token);
                var manifest = SpeechPackFormat.ReadManifest(Path.Combine(directory, "manifest.json"), token: token);
                foreach (var clip in manifest.Entries) SpeechPackFormat.ValidateEntry(directory, clip);
            }
            await Build(stage, whole);
            await Build(Path.Combine(stage, NavigationSpeechPack.DirectoryName),
                fragments.ToDictionary(pair => pair.Key, pair => pair.Value.Samples, StringComparer.Ordinal));
            await File.WriteAllTextAsync(Path.Combine(stage, "context-provenance.json"),
                JsonSerializer.Serialize(fragments.Values.Select(clip => clip.Provenance), Json), token);
            await File.WriteAllTextAsync(Path.Combine(stage, "speech-v1-report.json"), JsonSerializer.Serialize(Report(), Json), token);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, output);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static string Key(V1SpeechJob job) => (job.Fragment is null ? "whole/" : "fragment/") + job.Key;
    private static V1SpeechJob Whole(string text) => new(text, text, null);
    private static IEnumerable<V1SpeechJob> DefaultFixedJobs()
    {
        var fragments = ContextualSpeech.ReadPlan().Items.Select(part => part.Text).ToHashSet(StringComparer.Ordinal);
        return SpeechTextCatalog.DefaultTexts.Where(text => !fragments.Contains(text))
            .Concat(SpeechFallbackCatalog.Texts).Select(Whole).Concat(FixedClips());
    }

    private static IEnumerable<V1SpeechJob> FixedClips()
    {
        var examples = new[]
        {
            new SpeechUtterance("准备出发，全程一点二公里，大约需要两分钟。", new(Journey: new("准备出发，", "一点二", true, "两", 0, 0))),
            new SpeechUtterance("重新规划路线，全程三百米，大约需要一分钟。", new(Journey: new("重新规划路线，", "三百", false, "一", 0, 0))),
            new SpeechUtterance("五百米处，有测速照相，限速八十。", new(Camera: new("米处，有测速照相，限速", "五百", "八十", 80))),
            new SpeechUtterance("两百米处，有测速照相。", new(Camera: new("米处，有测速照相。", "两百", null, null))),
        };
        foreach (var utterance in examples)
            foreach (var part in SpeechFragmentPlan.Resolve(utterance).Where(part => part.Fixed))
                yield return new(part.Key, part.Text, new(part.Text, utterance.Text,
                    SpeechFragmentPlan.Resolve(utterance).Where(other => !other.Fixed).Select(other => other.Text).ToArray(),
                    part.Start, part.Start + part.Text.Length));
    }
}
