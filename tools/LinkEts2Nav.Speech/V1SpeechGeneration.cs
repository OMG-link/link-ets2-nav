using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

public sealed record V1SpeechJob(string Key, string Text, ContextFragment? Fragment)
{
    public string Input => Fragment?.CarrierText ?? Text;
}
public sealed record V1SpeechBatch(int Routes, int TotalRoutes, long? MinimumHeat, int DynamicCount);
public sealed record V1SpeechSelection(V1SpeechJob Job, long Heat, long Units)
{
    public V1RecordingPlan? RecordingPlan { get; init; }
}
public sealed record V1RecordingPlan(string Source, V1SpeechJob[] Targets)
{
    internal string Id => SpeechPack.Hash(JsonSerializer.SerializeToUtf8Bytes(this));
}
public sealed record V1SpeechReport(int Seed, long Budget, IReadOnlyList<V1SpeechBatch> Batches,
    IReadOnlyList<V1SpeechSelection> Selection, long PlannedUnits, long IssuedUnits)
{
    public string Unit => "字／单词";
    public string? Failure { get; init; }
    public IReadOnlyList<V1IssuedRequest> IssuedRequests { get; init; } = [];
}
public sealed record V1IssuedRequest(string Input, string? RecordingPlanId, long Units);

// A carrier request is the unit of cost, even when it yields several clips.
public sealed class V1SpeechGeneration
{
    internal sealed record Carrier(byte[] Samples, ContextTimestamps? Timestamps);
    private sealed record Candidate(V1SpeechJob Job, long Heat);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string cache;
    private readonly ContextClipCache clipCache;
    private readonly string model;
    private readonly string voice;
    private readonly bool supportsCuts;
    private readonly Func<string, byte[]?>? readProviderCache;
    private readonly List<V1IssuedRequest> issued = [];
    private readonly Dictionary<string, Candidate> heat = new(StringComparer.Ordinal);
    private readonly HashSet<string> fixedKeys;
    private readonly V1SpeechJob[] fixedJobs;
    private readonly List<V1SpeechBatch> batches = [];
    private readonly int seed;
    private readonly long budget;
    private V1SpeechSelection[] selection = [];
    private int batchSize = 100;
    private int routes;
    private bool finished;
    private long spent;

    public V1SpeechGeneration(int seed, long budget, string cache)
        : this(seed, budget, cache, DefaultFixedJobs()) { }

    internal V1SpeechGeneration(int seed, long budget, string cache, IEnumerable<V1SpeechJob> fixedJobs)
        : this(seed, budget, Path.Combine(cache, QwenPackGenerator.Model, QwenPackGenerator.Voice),
            QwenPackGenerator.Model, QwenPackGenerator.Voice, true, fixedJobs) { }

    internal V1SpeechGeneration(int seed, long budget, string cache, string model, string voice, bool supportsCuts,
        IEnumerable<V1SpeechJob> fixedJobs, Func<string, byte[]?>? readProviderCache = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        this.seed = seed;
        this.budget = budget;
        this.cache = cache;
        this.model = model;
        this.voice = voice;
        this.supportsCuts = supportsCuts;
        this.readProviderCache = readProviderCache;
        clipCache = new(Path.Combine(cache, "fragments"), model, voice);
        this.fixedJobs = fixedJobs.DistinctBy(Key).ToArray();
        fixedKeys = this.fixedJobs.Select(Key).ToHashSet(StringComparer.Ordinal);
    }

    internal void PlanOrdered(IEnumerable<V1SpeechJob> jobs, CancellationToken token)
    {
        selection = Select(jobs.DistinctBy(Key).Select(job => new Candidate(job, 0)).ToArray(), token);
        finished = true;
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

    private V1SpeechSelection[] Select(IReadOnlyList<Candidate> candidates, CancellationToken token)
    {
        // Freeze every known target of a dedicated request before any synthesis. A newly
        // discovered target changes the identity even if the carrier text stays the same.
        var plans = candidates.Select(row => row.Job).Where(job => job.Fragment is not null)
            .GroupBy(job => job.Input, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new V1RecordingPlan(group.Key,
                group.OrderBy(job => job.Key, StringComparer.Ordinal).ToArray()), StringComparer.Ordinal);
        var available = new HashSet<string>(StringComparer.Ordinal);
        var coveredByCache = new HashSet<string>(StringComparer.Ordinal);
        if (!supportsCuts)
            foreach (var plan in plans.Values)
            {
                int end = 0;
                foreach (var part in plan.Targets.OrderBy(job => job.Fragment!.StartChar))
                {
                    token.ThrowIfCancellationRequested();
                    var fragment = part.Fragment!;
                    if (fragment.StartChar != end || clipCache.Read(part.Key, fragment) is null) break;
                    end = fragment.EndChar;
                }
                if (end == plan.Source.Length) coveredByCache.Add(plan.Source);
            }
        var chosen = new List<V1SpeechSelection>();
        long left = budget;
        foreach (var row in candidates)
        {
            var job = row.Job;
            token.ThrowIfCancellationRequested();
            if (job.Fragment is null && coveredByCache.Contains(job.Input)) continue;
            var plan = job.Fragment is null ? null : plans[job.Input];
            string request = RequestKey(job.Input, plan);
            bool cached = available.Contains(request) || (job.Fragment is {} fragment
                ? clipCache.Read(job.Key, fragment) is not null : ReadWhole(job.Input) is not null);
            if (job.Fragment is not null && !supportsCuts && !cached) continue;
            long cost = cached ? 0 : SpeechBudgetUnits.Count(job.Input);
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
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return readProviderCache?.Invoke(input); }
    }

    public V1SpeechReport Report() => new(seed, budget, batches.ToArray(), selection, selection.Sum(row => row.Units), spent)
        { IssuedRequests = issued.ToArray() };

    public Task GenerateAsync(string output, string keys, CancellationToken token)
    {
        string? key = null;
        return GenerateAsync(output, async (input, plan, charged, cancel) =>
        {
            key ??= await QwenPackGenerator.ReadKeyAsync(keys);
            cancel.ThrowIfCancellationRequested();
            return await QwenPackGenerator.RecordAsync(key, input, plan is not null, charged, cancel);
        }, token);
    }

    internal async Task GenerateAsync(string output, Func<string, bool, Action, CancellationToken, Task<Carrier>> synthesize,
        CancellationToken token, Action<long, int, int>? progress = null) =>
        await GenerateAsync(output, (input, plan, charged, cancel) =>
            synthesize(input, plan is not null, charged, cancel), token, progress);

    private async Task GenerateAsync(string output, Func<string, V1RecordingPlan?, Action, CancellationToken, Task<Carrier>> synthesize,
        CancellationToken token, Action<long, int, int>? progress = null)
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

        Task<Carrier>? Acquire(string input, V1RecordingPlan? plan)
        {
            token.ThrowIfCancellationRequested();
            long cost = SpeechBudgetUnits.Count(input);
            if (cost > budget - spent) return null;
            return synthesize(input, plan, () =>
            {
                token.ThrowIfCancellationRequested();
                spent += cost;
                issued.Add(new(input, plan?.Id, cost));
                progress?.Invoke(spent, whole.Count, fragments.Count);
            }, token);
        }

        var prepared = new Dictionary<string, ContextClip>(StringComparer.Ordinal);
        async Task<bool> FillMissing(V1RecordingPlan plan)
        {
            var missing = new List<V1SpeechJob>();
            foreach (var row in targets[plan.Id])
            {
                token.ThrowIfCancellationRequested();
                var job = row.Job;
                if (fragments.ContainsKey(job.Key) || prepared.ContainsKey(job.Key)) continue;
                if (clipCache.Read(job.Key, job.Fragment!) is {} cached) prepared.Add(job.Key, cached);
                else missing.Add(job);
            }
            if (missing.Count == 0) return true;
            if (Acquire(plan.Source, plan) is not {} request) return false;
            var carrier = await request;
            foreach (var job in missing)
            {
                token.ThrowIfCancellationRequested();
                var clip = clipCache.Cut(job.Key, job.Fragment!, plan.Id, carrier.Samples, carrier.Timestamps);
                token.ThrowIfCancellationRequested();
                clipCache.Save(clip);
                prepared.Add(job.Key, clip);
            }
            return true;
        }

        try
        {
            foreach (var row in selection)
            {
                token.ThrowIfCancellationRequested();
                var job = row.Job;
                if (row.RecordingPlan is {} plan)
                {
                    if (!prepared.Remove(job.Key, out var clip))
                    {
                        clip = clipCache.Read(job.Key, job.Fragment!);
                        if (clip is null)
                        {
                            if (!supportsCuts) continue;
                            if (!await FillMissing(plan)) break;
                            clip = prepared[job.Key];
                            prepared.Remove(job.Key);
                        }
                    }
                    fragments.Add(job.Key, clip);
                }
                else
                {
                    var samples = ReadWhole(job.Input);
                    if (samples is null)
                    {
                        if (Acquire(job.Input, null) is not {} request) break;
                        samples = (await request).Samples;
                        token.ThrowIfCancellationRequested();
                        string path = WholePath(job.Input);
                        PcmAudio.Write(path, samples);
                        File.WriteAllText(path + ".sha256", SpeechPackFormat.HashFile(path));
                    }
                    whole.Add(job.Key, samples);
                }
                progress?.Invoke(spent, whole.Count, fragments.Count);
            }

            if (whole.Count + fragments.Count == 0) return;

            async Task Build(string directory, Dictionary<string, byte[]> clips)
            {
                if (clips.Count == 0) return;
                await SpeechPackBuilder.BuildAsync(directory, model, voice, clips.Keys,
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
