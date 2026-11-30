using System.Globalization;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.Probe;

internal static class SpeechV1Audit
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static int Run(NearbyCameraScanner scanner, System.Numerics.Vector3 center, float radius, int seed,
        string output, IReadOnlyDictionary<string, string> options)
    {
        long budget = long.Parse(options["--speech-v1-budget"], CultureInfo.InvariantCulture);
        string cache = options.GetValueOrDefault("--speech-v1-cache") ??
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "speech-v1-carriers");
        IReadOnlyDictionary<string,long>? costs = null;
        if (options.TryGetValue("--speech-v1-token-costs", out string? costFile))
            costs = JsonSerializer.Deserialize<Dictionary<string,long>>(File.ReadAllText(costFile))
                ?? throw new InvalidDataException("Empty token cost file.");
        using var counter = options.TryGetValue("--speech-v1-token-endpoint", out string? endpoint)
            ? new V1SpeechTokenCounter(endpoint) : null;
        if (counter is not null && costs is not null) throw new ArgumentException("Choose one input token counter.");
        var generation = counter is null ? new V1SpeechGeneration(seed, budget, cache, costs)
            : V1SpeechGeneration.WithTokenCounter(seed, budget, cache, counter.Count);
        using var cancellation = new CancellationTokenSource();
        string? failure = null;
        void Cancel(object? sender, ConsoleCancelEventArgs args) { args.Cancel = true; cancellation.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            int result = RandomRouteAudit.Run(scanner, center, radius, 100, seed, output, cues =>
            {
                foreach (var cue in cues)
                {
                    var parts = SpeechFragmentPlan.Resolve(cue);
                    generation.AddCue(cue.Text, parts.Select(part => new V1SpeechJob(part.Key, part.Text,
                        new(part.Text, cue.Text, parts.Where(other => !other.Fixed).Select(other => other.Text).ToArray(),
                            part.Start, part.Start + part.Text.Length))));
                }
                try { return generation.CompleteRoute(cancellation.Token); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    failure = error.Message;
                    Console.Error.WriteLine(failure);
                    throw;
                }
            }, cancellation.Token);
            if (result == 0 && options.TryGetValue("--speech-v1-pack", out string? pack))
                generation.GenerateAsync(pack, options.GetValueOrDefault("--speech-v1-keys") ?? ".api-keys", cancellation.Token)
                    .GetAwaiter().GetResult();
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            failure = "Speech generation canceled.";
            Console.Error.WriteLine("Speech V1 generation canceled.");
            return 130;
        }
        catch (Exception error)
        {
            failure = error.Message;
            throw;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            string report = Path.ChangeExtension(Path.GetFullPath(output), ".speech-v1.json");
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, JsonSerializer.Serialize(generation.Report() with { Failure = failure }, Json));
        }
    }
}
