using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

public sealed record V1SpeechJob(string Key, string Text, ContextFragment? Fragment)
{
    public string Input => Fragment?.CarrierText ?? Text;
    public string? CarrierGroup { get; init; }
    internal string Group => CarrierGroup ?? Input;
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
    private readonly bool templateMode;
    private readonly PackGenerationTarget? target;
    private readonly string? profile;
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
        IEnumerable<V1SpeechJob> fixedJobs, PackGenerationTarget? target = null, string? profile = null,
        bool templateMode = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        this.seed = seed;
        this.budget = budget;
        this.cache = cache;
        this.model = model;
        this.voice = voice;
        this.supportsCuts = supportsCuts;
        this.templateMode = templateMode;
        this.target = target;
        this.profile = profile;
        clipCache = new(Path.Combine(cache, "fragments"), model, voice);
        this.fixedJobs = fixedJobs.DistinctBy(Key).ToArray();
        fixedKeys = this.fixedJobs.Select(Key).ToHashSet(StringComparer.Ordinal);
    }

    internal void PlanOrdered(IEnumerable<V1SpeechJob> jobs, CancellationToken token)
    {
        selection = Select(jobs.Select(job => new Candidate(job, 0)).ToArray(), token, out _);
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

    internal void AddTemplateCue(string text, SpeechTemplateUse use, long repetitions = 1)
    {
        if (finished) throw new InvalidOperationException("Speech sampling has finished.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(repetitions);
        foreach (var job in TemplateSpeechJobs.Dynamic(text, use))
            Count(job, repetitions, includeFixed: true);
    }

    private bool PlanTemplateHeat(CancellationToken token)
    {
        var ranked = heat.Values.Where(candidate => !fixedKeys.Contains(Key(candidate.Job))).OrderByDescending(candidate => candidate.Heat);
        selection = Select(fixedJobs.Select(job => new Candidate(job, 0)).Concat(ranked).ToArray(), token, out bool fixedOverflow)
            .Select(row => fixedKeys.Contains(Key(row.Job)) && heat.TryGetValue(Key(row.Job), out var counted)
                ? row with { Heat = counted.Heat } : row).ToArray();
        var dynamic = selection.Where(item => !fixedKeys.Contains(Key(item.Job))).ToArray();
        long? minimum = dynamic.Length == 0 ? null : dynamic[^1].Heat;
        return minimum >= 3 || fixedOverflow || (minimum is null && ranked.Any());
    }

    private void Count(V1SpeechJob job, long repetitions = 1, bool includeFixed = false)
    {
        string key = Key(job);
        if (!includeFixed && fixedKeys.Contains(key)) return;
        heat[key] = heat.TryGetValue(key, out var prior)
            ? prior with { Heat = checked(prior.Heat + repetitions) }
            : new(job, repetitions);
    }

    internal int CompleteTemplateRoute(CancellationToken token)
    {
        if (finished) throw new InvalidOperationException("Speech sampling has finished.");
        routes++;
        if (routes == TemplateRouteTarget) FinishTemplateBatch(token);
        return finished ? routes : TemplateRouteTarget;
    }

    internal int TemplateRouteTarget => checked((batches.Count == 0 ? 0 : batches[^1].TotalRoutes) + batchSize);
    internal bool SamplingFinished => finished;

    internal void AddTemplateBatch(SpeechSampleBatch sample, CancellationToken token)
    {
        if (finished || sample.Routes != batchSize || sample.Heat is null) throw new PackGenerationException("sample");
        foreach (var cue in sample.Heat)
        {
            token.ThrowIfCancellationRequested();
            AddTemplateCue(cue.Text, cue.Use, cue.Count);
        }
        routes = TemplateRouteTarget;
        FinishTemplateBatch(token);
    }

    private void FinishTemplateBatch(CancellationToken token)
    {
        finished = PlanTemplateHeat(token);
        var dynamic = selection.Where(item => !fixedKeys.Contains(Key(item.Job))).ToArray();
        batches.Add(new(batchSize, routes, dynamic.Length == 0 ? null : dynamic[^1].Heat, dynamic.Length));
        if (!finished) batchSize = checked(batchSize * 2);
    }

    public int CompleteRoute(CancellationToken token = default)
    {
        if (finished) throw new InvalidOperationException("Speech sampling has finished.");
        routes++;
        int previous = batches.Count == 0 ? 0 : batches[^1].TotalRoutes;
        if (routes - previous == batchSize)
        {
            var ranked = heat.Values.OrderByDescending(candidate => candidate.Heat);
            selection = Select(fixedJobs.Select(job => new Candidate(job, 0)).Concat(ranked).ToArray(), token, out bool fixedOverflow);
            var dynamic = selection.Where(item => item.Heat > 0).ToArray();
            long? minimum = dynamic.Length == 0 ? null : dynamic[^1].Heat;
            batches.Add(new(batchSize, routes, minimum, dynamic.Length));
            finished = minimum >= 3 || fixedOverflow || (minimum is null && heat.Count > 0);
            if (!finished) batchSize = checked(batchSize * 2);
        }
        return finished ? routes : checked((batches.Count == 0 ? 0 : batches[^1].TotalRoutes) + batchSize);
    }

    private V1SpeechSelection[] Select(IReadOnlyList<Candidate> candidates, CancellationToken token, out bool fixedOverflow)
    {
        if (templateMode) return SelectTemplates(candidates, token, out fixedOverflow);
        fixedOverflow = false;
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var cannotCompose = new HashSet<string>(StringComparer.Ordinal);
        if (target is not null || !supportsCuts)
            foreach (var carrier in candidates.Select(row => row.Job).Where(job => job.Fragment is not null).GroupBy(job => job.Input))
            {
                int end = 0;
                bool complete = true;
                var origins = new HashSet<(string Model, string Voice, string? Profile)>();
                foreach (var part in carrier.DistinctBy(Key).OrderBy(job => job.Fragment!.StartChar))
                {
                    token.ThrowIfCancellationRequested();
                    var fragment = part.Fragment!;
                    if (fragment.StartChar != end) break;
                    end = fragment.EndChar;
                    if (ReadProof(part) is {} clip) origins.Add((clip.Model, clip.Voice, clip.Profile ?? ""));
                    else
                    {
                        complete = false;
                        origins.Add((model, voice, profile ?? ""));
                    }
                }
                if (end != carrier.Key.Length) continue;
                if (complete && origins.Count == 1) covered.Add(carrier.Key);
                else if (origins.Count > 1 && target is not null) cannotCompose.Add(carrier.Key);
            }
        var whole = candidates.Where(row => row.Job.Fragment is null).Select(row => row.Job.Input).ToHashSet(StringComparer.Ordinal);
        candidates = candidates.Where(row => row.Job.Fragment is null ||
            target is null || fixedKeys.Contains(Key(row.Job)) || !whole.Contains(row.Job.Input) ||
            (!target.HasWhole(row.Job.Input) && !cannotCompose.Contains(row.Job.Input)))
            .DistinctBy(row => Key(row.Job)).ToArray();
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
            if (job.Fragment is null && covered.Contains(job.Input) && !HasWhole(job.Input)) continue;
            var plan = job.Fragment is null ? null : plans[job.Input];
            string request = RequestKey(job.Input, plan);
            bool cached = available.Contains(request) || (job.Fragment is not null
                ? ReadProof(job) is not null : HasWhole(job.Input));
            if (job.Fragment is not null && !supportsCuts && !cached) continue;
            long cost = cached ? 0 : SpeechBudgetUnits.Count(job.Input);
            if (cost > left)
            {
                fixedOverflow = row.Heat == 0;
                break;
            }
            left -= cost;
            if (!cached) available.Add(request);
            chosen.Add(new(job, row.Heat, cost) { RecordingPlan = plan });
        }
        return chosen.ToArray();
    }

    private V1SpeechSelection[] SelectTemplates(IReadOnlyList<Candidate> candidates, CancellationToken token, out bool fixedOverflow)
    {
        var plans = candidates.Select(row => row.Job).Where(job => job.Fragment is not null)
            .GroupBy(job => job.Group, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new V1RecordingPlan(group.First().Input, group.ToArray()), StringComparer.Ordinal);
        var charged = new HashSet<string>(StringComparer.Ordinal);
        var chosen = new List<V1SpeechSelection>();
        long left = budget;
        fixedOverflow = false;
        foreach (var row in candidates.DistinctBy(row => Key(row.Job)))
        {
            token.ThrowIfCancellationRequested();
            var job = row.Job;
            var plan = job.Fragment is null ? null : plans[job.Group];
            bool covered = plan is null ? HasWhole(job.Key) : ReadProof(job) is not null;
            if (row.Heat > 0 && covered) continue;
            long cost = covered || plan is not null && charged.Contains(plan.Id) ? 0 : SpeechBudgetUnits.Count(job.Input);
            if (cost > left)
            {
                fixedOverflow = row.Heat == 0;
                break;
            }
            if (cost > 0 && plan is not null) charged.Add(plan.Id);
            left -= cost;
            chosen.Add(new(job, row.Heat, cost) { RecordingPlan = plan });
        }
        return chosen.ToArray();
    }

    private static string RequestKey(string input, V1RecordingPlan? plan) => plan is null ? SpeechPack.FileName(input) : plan.Id;
    private bool HasWhole(string input) => target?.HasWhole(input) ?? (ReadWhole(input) is not null);

    private ContextClipProvenance? ReadProof(V1SpeechJob job)
    {
        var proof = target is null ? ReadClip(job)?.Provenance : target.ClipProof(job.Key, job.Text);
        if (!templateMode || proof is null || job.Fragment is null) return proof;
        var prior = proof.Fragment;
        var expected = job.Fragment;
        return prior.CarrierText == expected.CarrierText && prior.StartChar == expected.StartChar &&
            prior.EndChar == expected.EndChar && prior.FilledWords.SequenceEqual(expected.FilledWords, StringComparer.Ordinal)
            ? proof : null;
    }

    private ContextClip? ReadClip(V1SpeechJob job) => target is null ? clipCache.Read(job.Key, job.Fragment!) : null;

    private string WholePath(string input) => Path.Combine(cache, SpeechPack.FileName(input));

    private byte[]? ReadWhole(string input)
    {
        if (target is not null) return null;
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

        int reusedWhole = 0, reusedComposed = 0;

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
                progress?.Invoke(spent, whole.Count + reusedWhole, fragments.Count + reusedComposed);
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
                if (fragments.ContainsKey(job.Key) || prepared.ContainsKey(job.Key) ||
                    (target is not null && ReadProof(job) is not null)) continue;
                if (ReadClip(job) is {} cached) prepared.Add(job.Key, cached);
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
                if (target is null) clipCache.Save(clip);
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
                if (row.RecordingPlan is not null && (target is not null && ReadProof(job) is not null))
                    reusedComposed++;
                else if (row.RecordingPlan is {} recordingPlan)
                {
                    if (!prepared.Remove(job.Key, out var clip))
                    {
                        clip = ReadClip(job);
                        if (clip is null)
                        {
                            if (!supportsCuts)
                            {
                                if (templateMode) throw new PackGenerationException("timestamps");
                                continue;
                            }
                            if (!await FillMissing(recordingPlan)) break;
                            clip = prepared[job.Key];
                            prepared.Remove(job.Key);
                        }
                    }
                    fragments.Add(job.Key, clip);
                }
                else if (target?.HasWhole(job.Key) == true)
                {
                    if (target.IsComposed(job.Key)) reusedComposed++;
                    else reusedWhole++;
                }
                else
                {
                    var samples = ReadWhole(job.Key);
                    if (samples is null)
                    {
                        if (Acquire(job.Input, null) is not {} request) break;
                        samples = (await request).Samples;
                        token.ThrowIfCancellationRequested();
                        if (target is null)
                        {
                            string path = WholePath(job.Key);
                            PcmAudio.Write(path, samples);
                            File.WriteAllText(path + ".sha256", SpeechPackFormat.HashFile(path));
                        }
                    }
                    whole.Add(job.Key, samples);
                }
                progress?.Invoke(spent, whole.Count + reusedWhole, fragments.Count + reusedComposed);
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
    internal static IEnumerable<V1SpeechJob> DefaultFixedJobs()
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
