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
        var generation = new V1SpeechGeneration(seed, budget, cache, costs);
        using var cancellation = new CancellationTokenSource();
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
                return generation.CompleteRoute();
            }, cancellation.Token);
            if (result == 0 && options.TryGetValue("--speech-v1-pack", out string? pack))
                generation.GenerateAsync(pack, options.GetValueOrDefault("--speech-v1-keys") ?? ".api-keys", cancellation.Token)
                    .GetAwaiter().GetResult();
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("Speech V1 generation canceled.");
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            string report = Path.ChangeExtension(Path.GetFullPath(output), ".speech-v1.json");
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, JsonSerializer.Serialize(generation.Report(), Json));
        }
    }
}
