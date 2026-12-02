using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal sealed class PackGenerationException(string code) : Exception(code) { public string Code { get; } = code; }

internal static class PopularSpeechPack
{
    public static async Task<int> RunWorkerAsync()
    {
        using var stop = new CancellationTokenSource();
        static void Send(GenerationReply reply) { Console.WriteLine(JsonSerializer.Serialize(reply)); Console.Out.Flush(); }
        var status = new GenerationReply("progress");
        try
        {
            var line = await Console.In.ReadLineAsync();
            var job = JsonSerializer.Deserialize<GenerationJob>(line ?? "") ?? throw new PackGenerationException("request");
            // The parent holds stdin open for this job. EOF also stops requests if the host exits.
            void WatchEof() => _ = Task.Run(() =>
            {
                try { Console.In.ReadLine(); }
                finally { try { stop.Cancel(); } catch (ObjectDisposedException) { } }
            });
            status = status with { Budget = job.Budget };
            if (job.Preview)
            {
                using var source = new BudgetSpeechSource(job);
                Send(SpeechPackPublication.Preview(job, source.Profile, stop.Token));
                return 0;
            }
            if (!job.TemplateMode) WatchEof();
            if (job.TemplateMode)
            {
                await GenerateTemplatesAsync(job, update => { status = update; Send(update); }, planner =>
                {
                    while (!planner.SamplingFinished)
                    {
                        Send(new("sample", Total: planner.TemplateRouteTarget, Budget: job.Budget));
                        var batch = Console.In.ReadLine() ?? throw new OperationCanceledException(stop.Token);
                        planner.AddTemplateBatch(JsonSerializer.Deserialize<SpeechSampleBatch>(batch)
                            ?? throw new PackGenerationException("sample"), stop.Token);
                    }
                    WatchEof();
                    return true;
                }, stop.Token);
            }
            else await GenerateAsync(job, update => { status = update; Send(update); }, stop.Token);
            Send(status with { Kind = "done" });
            return 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            string code = e switch {
                OperationCanceledException => stop.IsCancellationRequested ? "cancelled" : "timeout",
                UnavailableModelResource => "local-model",
                PackGenerationException error => error.Code,
                HttpRequestException => "http",
                JsonException => "template",
                InvalidDataException when e.Data["SpeechFragment"] is string => "fragment",
                InvalidDataException => "pack",
                UnauthorizedAccessException or IOException => "storage",
                _ => "worker"
            };
            int? http = e is HttpRequestException { StatusCode: { } httpStatus } ? (int)httpStatus : null;
            Send(status with { Kind = "error", Code = code, HttpStatus = http, Fragment = e.Data["SpeechFragment"] as string });
            return 2;
        }
    }

    internal static async Task GenerateTemplatesAsync(GenerationJob job, Action<GenerationReply> progress,
        Func<V1SpeechGeneration, bool> sample, CancellationToken token)
    {
        using var audio = new BudgetSpeechSource(job);
        await SpeechPackPublication.RunAsync(job, audio.Profile, audio.SupportsCuts, audio.SynthesizeAsync, sample,
            seed: 0, fixedJobs: null, progress, token);
    }

    private static async Task GenerateAsync(GenerationJob job, Action<GenerationReply> progress, CancellationToken token)
    {
        if (job.Budget < 1) throw new PackGenerationException("budget");
        if (job.Candidates is null || job.Candidates.Any(c => c is null || c.PlayedCount < 1 ||
            !double.IsFinite(c.PreparationMilliseconds) || c.PreparationMilliseconds < 0 || string.IsNullOrWhiteSpace(c.Text)))
            throw new PackGenerationException("request");
        var jobs = new SpeechJobs(1, "fixed", job.Candidates.Select(c => new SpeechJob(c.Text, SpeechPack.FileName(c.Text))).ToArray());
        SpeechPackCommands.Validate(jobs);
        SpeechPackCommands.ValidateManifest(jobs, job.Model, job.Voice);
        using var audio = new BudgetSpeechSource(job);
        var candidates = job.Candidates.OrderByDescending(c => c.PlayedCount).ThenByDescending(c => c.PreparationMilliseconds)
            .ThenBy(c => c.Text, StringComparer.Ordinal);
        await SpeechPackPublication.RunAsync(job, audio.Profile, audio.SupportsCuts, audio.SynthesizeAsync, generator =>
        {
            generator.PlanOrdered(OrderedJobs(candidates), token);
            return true;
        }, 0, [], progress, token);
    }

    internal static IEnumerable<V1SpeechJob> OrderedJobs(IEnumerable<GenerationCandidate> candidates)
    {
        foreach (var candidate in candidates)
        {
            var parts = SpeechFragmentPlan.Resolve(new(candidate.Text, candidate.Content));
            var fills = parts.Where(part => !part.Fixed).Select(part => part.Text).ToArray();
            foreach (var part in parts)
                yield return new(part.Key, part.Text,
                    new(part.Text, candidate.Text, fills, part.Start, part.Start + part.Text.Length));
            yield return new(candidate.Text, candidate.Text, null);
        }
    }
}
