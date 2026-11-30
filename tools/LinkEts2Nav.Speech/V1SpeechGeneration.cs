using System.Text;
using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

public sealed record V1SpeechJob(string Key, string Text, ContextFragment? Fragment)
{
    public string Input => Fragment?.CarrierText ?? Text;
}
public sealed record V1SpeechBatch(int Routes, int TotalRoutes, long? MinimumHeat, int DynamicCount);
public sealed record V1SpeechSelection(V1SpeechJob Job, long Heat, long Tokens);
public sealed record V1SpeechReport(int Seed, long Budget, string CostBasis, IReadOnlyList<V1SpeechBatch> Batches,
    IReadOnlyList<V1SpeechSelection> Selection, long SpentTokens);

// A carrier request is the unit of cost, even when it yields several clips.
public sealed class V1SpeechGeneration
{
    internal sealed record Carrier(byte[] Samples, ContextTimestamps? Timestamps);
    private sealed record Candidate(V1SpeechJob Job, long Heat);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string cache;
    private readonly Func<string, long> tokenCost;
    private readonly Dictionary<string, Carrier?> verified = new(StringComparer.Ordinal);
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

    internal V1SpeechGeneration(int seed, long budget, string cache, IReadOnlyDictionary<string, long>? tokenCosts,
        IEnumerable<V1SpeechJob> fixedJobs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        this.seed = seed;
        this.budget = budget;
        this.cache = Path.Combine(cache, QwenPackGenerator.Model, QwenPackGenerator.Voice);
        tokenCost = tokenCosts is null ? value => Encoding.UTF8.GetByteCount(value) : value =>
            tokenCosts.TryGetValue(value, out long count) && count >= 0 ? count :
                throw new InvalidDataException("Missing nonnegative token count for " + value);
        costBasis = tokenCosts is null ? "utf-8-byte-estimate" : "provided-input-token-counts";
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

    public int CompleteRoute()
    {
        if (finished) throw new InvalidOperationException("Speech sampling has finished.");
        routes++;
        int previous = batches.Count == 0 ? 0 : batches[^1].TotalRoutes;
        if (routes - previous == batchSize)
        {
            var ranked = heat.Values.OrderByDescending(candidate => candidate.Heat);
            selection = Select(fixedJobs.Select(job => new Candidate(job, 0)).Concat(ranked));
            var dynamic = selection.Where(item => item.Heat > 0).ToArray();
            long? minimum = dynamic.Length == 0 ? null : dynamic[^1].Heat;
            batches.Add(new(batchSize, routes, minimum, dynamic.Length));
            finished = minimum >= 3 || selection.Length < fixedJobs.Length || (minimum is null && heat.Count > 0);
            if (!finished) batchSize = checked(batchSize * 2);
        }
        return finished ? routes : checked((batches.Count == 0 ? 0 : batches[^1].TotalRoutes) + batchSize);
    }

    private V1SpeechSelection[] Select(IEnumerable<Candidate> candidates)
    {
        var available = new HashSet<string>(StringComparer.Ordinal);
        var chosen = new List<V1SpeechSelection>();
        long left = budget;
        foreach (var row in candidates)
        {
            var job = row.Job;
            bool cached = available.Contains(job.Input) || FindCarrier(job) is not null;
            long cost = cached ? 0 : tokenCost(job.Input);
            if (cost > left) break;
            left -= cost;
            if (!cached) available.Add(job.Input);
            chosen.Add(new(job, row.Heat, cost));
        }
        return chosen.ToArray();
    }

    private Carrier? FindCarrier(V1SpeechJob job)
    {
        string text = job.Input;
        if (!verified.TryGetValue(text, out var carrier))
        {
            string path = Path.Combine(cache, SpeechPack.FileName(text));
            try
            {
                string checksum = File.ReadAllText(path + ".sha256");
                using var wav = File.OpenRead(path);
                SpeechPackFormat.Verify(wav, checksum);
                wav.Position = 0;
                byte[] pcm = PcmAudio.Read(wav);
                var timing = File.Exists(path + ".timestamps.json")
                    ? JsonSerializer.Deserialize<ContextTimestamps>(File.ReadAllText(path + ".timestamps.json")) : null;
                if (timing is not null && (timing.SourceText != text || timing.PcmSha256 != SpeechPack.Hash(pcm))) timing = null;
                carrier = new(pcm, timing);
            }
            catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { carrier = null; }
            verified.Add(text, carrier);
        }
        if (carrier is null || job.Fragment is null) return carrier;
        if (carrier.Timestamps is null) return null;
        try { _ = ContextualSpeech.Locate(job.Fragment, carrier.Timestamps, carrier.Samples); }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return null; }
        return carrier;
    }

    public V1SpeechReport Report() => new(seed, budget, costBasis, batches.ToArray(), selection, spent);

    public Task GenerateAsync(string output, string keys, CancellationToken token)
    {
        string? key = null;
        return GenerateAsync(output, async (input, timing, charged, cancel) =>
        {
            key ??= await QwenPackGenerator.ReadKeyAsync(keys);
            cancel.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var events = new List<TimestampOutput>();
            charged();
            byte[] pcm = await QwenPackGenerator.GenerateAsync(key, input, timeout.Token, timestamps: timing,
                observeOutput: timing ? (item, samples) => events.Add(new(item, samples)) : null);
            return new(pcm, timing ? new(1, input, SpeechPack.Hash(pcm), events.ToArray()) : null);
        }, token);
    }

    internal async Task GenerateAsync(string output, Func<string, bool, Action, CancellationToken, Task<Carrier>> synthesize,
        CancellationToken token)
    {
        if (!finished) throw new InvalidOperationException("Speech sampling has not reached its stopping condition.");
        if (selection.Length == 0) return;
        output = Path.GetFullPath(output);
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("The V1 output must be a new directory.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string stage = output + ".new-" + Guid.NewGuid().ToString("N");
        var timed = selection.Where(row => row.Job.Fragment is not null).Select(row => row.Job.Input).ToHashSet(StringComparer.Ordinal);
        var used = new Dictionary<string, Carrier>(StringComparer.Ordinal);
        var whole = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var fragments = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var cuts = new List<object>();
        try
        {
            foreach (var row in selection)
            {
                token.ThrowIfCancellationRequested();
                var job = row.Job;
                if (!used.TryGetValue(job.Input, out var carrier) || (job.Fragment is not null && carrier.Timestamps is null))
                {
                    carrier = FindCarrier(job);
                    if (carrier is null)
                    {
                        long cost = tokenCost(job.Input);
                        if (cost > budget - spent) throw new InvalidDataException("The selected input would exceed the remaining budget.");
                        carrier = await synthesize(job.Input, timed.Contains(job.Input), () => spent += cost, token);
                        SaveCarrier(job.Input, carrier);
                    }
                    used[job.Input] = carrier;
                }
                if (job.Fragment is {} fragment)
                {
                    var cut = ContextualSpeech.Locate(fragment, carrier.Timestamps!, carrier.Samples);
                    fragments.Add(job.Key, carrier.Samples[(cut.StartSample * 2)..(cut.EndSample * 2)]);
                    cuts.Add(new { job.Key, Fragment = fragment, Slice = cut, SourcePcmSha256 = SpeechPack.Hash(carrier.Samples) });
                }
                else whole.Add(job.Key, carrier.Samples);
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
            await Build(Path.Combine(stage, NavigationSpeechPack.DirectoryName), fragments);
            await File.WriteAllTextAsync(Path.Combine(stage, "context-provenance.json"), JsonSerializer.Serialize(cuts, Json), token);
            await File.WriteAllTextAsync(Path.Combine(stage, "speech-v1-report.json"), JsonSerializer.Serialize(Report(), Json), token);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, output);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private void SaveCarrier(string input, Carrier carrier)
    {
        string path = Path.Combine(cache, SpeechPack.FileName(input));
        PcmAudio.Write(path, carrier.Samples);
        if (carrier.Timestamps is {} timing)
            File.WriteAllText(path + ".timestamps.json", JsonSerializer.Serialize(timing, Json));
        File.WriteAllText(path + ".sha256", SpeechPackFormat.HashFile(path));
        verified[input] = carrier;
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
