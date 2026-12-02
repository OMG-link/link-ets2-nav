using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal static class V1SpeechReplay
{
    private sealed record Outcome(string Category, string? SpokenText, SpeechAudioSource? AudioSource, string? UnavailableReason);

    internal static int Run(string[] arguments)
    {
        if (arguments.Length < 7 || arguments[1] != "--routes" || arguments[3] != "--output")
            throw new ArgumentException("Use --replay-speech-v1 --routes ROUTES --output REPORT with worker options.");
        string? listening = null;
        int workerStart = 5;
        if (arguments.Length > 6 && arguments[5] == "--listening-dir")
        {
            listening = arguments[6];
            workerStart = 7;
        }
        var options = WorkerOptions.Parse(arguments[workerStart..]);
        using var input = File.OpenRead(arguments[2]);
        using var tree = JsonDocument.Parse(input);
        var pack = new SpeechPack(options.PackDirectory, options.CacheDirectory);
        var outcomes = new Dictionary<SpeechUtterance, Outcome>();
        var played = new List<object>();
        var auditions = new Dictionary<string, string>(StringComparer.Ordinal);
        var recordedTexts = listening is null ? [] : RecordedTexts(options.PackDirectory);
        var counts = new Dictionary<string,long>(StringComparer.Ordinal)
        {
            ["whole"] = 0, ["fragments"] = 0, ["hybrid"] = 0, ["fallback"] = 0, ["dynamic"] = 0, ["tone"] = 0
        };
        KokoroSynthesis? synthesis = null;
        try
        {
            foreach (var route in tree.RootElement.GetProperty("speechRoutes").EnumerateArray())
                foreach (var cue in route.GetProperty("played").EnumerateArray())
                {
                    var text = cue.GetProperty("text").GetString() ?? throw new InvalidDataException("Missing replay wording.");
                    var content = cue.GetProperty("content").Deserialize<SpeechContent>();
                    var utterance = new SpeechUtterance(text, content).AudioKey;
                    if (!outcomes.TryGetValue(utterance, out var outcome))
                    {
                        try
                        {
                            var result = pack.Render(utterance, value => (synthesis ??= new(options)).Generate(value), options.PreparedSpeechOnly);
                            string category = result.Source switch
                            {
                                SpeechAudioSource.Recording => "whole",
                                SpeechAudioSource.RecordedFragments => "fragments",
                                SpeechAudioSource.Hybrid => "hybrid",
                                SpeechAudioSource.RecordedFallback => "fallback",
                                SpeechAudioSource.LocalSynthesis => "dynamic",
                                _ => throw new InvalidDataException("Unexpected V1 playback audio source.")
                            };
                            outcome = new(category, result.SpokenText, result.Source, null);
                            if (listening is not null && category == "fragments" && !recordedTexts.Contains(text)
                                && !auditions.ContainsKey(text))
                            {
                                Directory.CreateDirectory(listening);
                                string name = SpeechPack.FileName(text);
                                File.Copy(result.Path, Path.Combine(listening, name), overwrite: true);
                                auditions.Add(text, name);
                            }
                        }
                        catch (Exception ex) when (ex is UnavailableModelResource or PreparedSpeechUnavailableException)
                        { outcome = new("tone", null, null, ex is UnavailableModelResource ? "MissingModel" : "MissingRecording"); }
                        outcomes.Add(utterance, outcome);
                    }
                    counts[outcome.Category]++;
                    played.Add(new { attempt = route.GetProperty("attempt").GetInt32(),
                        triggerId = cue.GetProperty("triggerId").GetString(), original = new SpeechUtterance(text, content),
                        spokenText = outcome.SpokenText, audioSource = outcome.AudioSource?.ToString(),
                        category = outcome.Category, unavailableReason = outcome.UnavailableReason });
                }
        }
        finally { synthesis?.Dispose(); }

        long total = counts.Values.Sum();
        var report = new { seed = tree.RootElement.GetProperty("seed").GetInt32(), total, counts, auditions, played,
            ratios = counts.ToDictionary(pair => pair.Key, pair => total == 0 ? 0d : (double)pair.Value / total) };
        string path = Path.GetFullPath(arguments[4]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static HashSet<string> RecordedTexts(string? directory)
    {
        if (directory is null) throw new ArgumentException("A V1 pack directory is required for listening exports.");
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var root = NavigationSpeechPack.Read(directory);
        if (root is not null) texts.UnionWith(root.Entries.Select(entry => entry.Text));
        using var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "context-provenance.json")));
        foreach (var item in provenance.RootElement.EnumerateArray())
            texts.Add(item.GetProperty("Fragment").GetProperty("CarrierText").GetString() ??
                throw new InvalidDataException("Missing carrier text in context provenance."));
        return texts;
    }
}
