using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal static class V1SpeechReplay
{
    private sealed record Outcome(string Category, string? FailureReason = null)
    {
        internal bool Playable => FailureReason is null;
    }

    internal static int Run(string[] arguments)
    {
        if (arguments.Length < 7 || arguments[1] != "--routes" || arguments[3] != "--output")
            throw new ArgumentException("请使用 --replay-speech-v1 --routes 路线报告 --output 统计报告，并附上语音工作进程参数。");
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
        using var preparation = new SpeechPreparation(options);
        var played = new List<object>();
        var auditions = new Dictionary<string, string>(StringComparer.Ordinal);
        var recordedTexts = listening is null ? [] : RecordedTexts(options.PackDirectory);
        var counts = new Dictionary<string,long>(StringComparer.Ordinal)
        {
            ["recording"] = 0, ["assembly"] = 0, ["tts"] = 0, ["failure"] = 0
        };
        foreach (var route in tree.RootElement.GetProperty("speechRoutes").EnumerateArray())
        {
            if (route.TryGetProperty("replayStatus", out var status) && !status.ValueEquals("completed"))
                continue;
            foreach (var cue in route.GetProperty("played").EnumerateArray())
            {
                var text = cue.GetProperty("text").GetString() ?? throw new InvalidDataException("Missing replay wording.");
                var content = cue.GetProperty("content").Deserialize<SpeechContent>();
                var original = new SpeechUtterance(text, content);
                var (result, outcome) = Prepare(preparation, original);
                if (listening is not null && result?.Source == SpeechAudioSource.RecordedFragments &&
                    !recordedTexts.Contains(text) && !auditions.ContainsKey(text))
                {
                    Directory.CreateDirectory(listening);
                    string name = SpeechPack.FileName(text);
                    File.Copy(result.Path, Path.Combine(listening, name), overwrite: true);
                    auditions.Add(text, name);
                }
                counts[outcome.Category]++;
                played.Add(new { attempt = route.GetProperty("attempt").GetInt32(),
                    triggerId = cue.GetProperty("triggerId").GetString(), original,
                    playable = outcome.Playable, category = outcome.Category, failureReason = outcome.FailureReason });
            }
        }

        long total = counts.Values.Sum();
        var report = new { seed = tree.RootElement.GetProperty("seed").GetInt32(), total, counts, auditions, played,
            ratios = counts.ToDictionary(pair => pair.Key, pair => total == 0 ? 0d : (double)pair.Value / total) };
        string path = Path.GetFullPath(arguments[4]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static (SpeechPack.Rendered? Audio, Outcome Outcome) Prepare(SpeechPreparation preparation, SpeechUtterance original)
    {
        try
        {
            var audio = preparation.Prepare(original, originalOnly: true);
            string category = audio.Source switch
            {
                SpeechAudioSource.Recording => "recording",
                SpeechAudioSource.RecordedFragments or SpeechAudioSource.Hybrid => "assembly",
                SpeechAudioSource.LocalSynthesis => "tts",
                _ => throw new InvalidDataException("Unexpected audio source for the original announcement.")
            };
            return (audio, new(category));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            string reason = error switch
            {
                SpeechNameUnavailableException => "NameUnavailable",
                UnavailableModelResource { InnerException: not null } => "UnreadableModel",
                UnavailableModelResource => "MissingModel",
                PreparedSpeechUnavailableException => "MissingRecording",
                InvalidDataException => "InvalidAudioOrWording",
                IOException or UnauthorizedAccessException => "AudioReadOrWriteError",
                _ => "PreparationError"
            };
            return (null, new("failure", reason));
        }
    }

    private static HashSet<string> RecordedTexts(string? directory)
    {
        if (directory is null) throw new ArgumentException("导出试听文件时，请指定语音包目录。");
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var root = NavigationSpeechPack.Read(directory);
        if (root is not null) texts.UnionWith(root.Entries.Select(entry => entry.Text));
        string path = Path.Combine(directory, "context-provenance.json");
        if (!File.Exists(path)) return texts;
        using var provenance = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in provenance.RootElement.EnumerateArray())
            texts.Add(item.GetProperty("Fragment").GetProperty("CarrierText").GetString() ??
                throw new InvalidDataException("Missing carrier text in context provenance."));
        return texts;
    }
}
