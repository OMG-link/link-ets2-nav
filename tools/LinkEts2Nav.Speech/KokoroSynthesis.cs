using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SherpaOnnx;

namespace LinkEts2Nav.Speech;

internal sealed class UnavailableModelResource(string path, Exception? readError = null)
    : Exception(readError?.Message ?? "Required model resource missing or empty: " + path, readError)
{
    internal string ResourcePath { get; } = path;
}

internal sealed class KokoroSynthesis : IDisposable
{
    private static readonly string[] ModelFiles =
        ["model.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt", "lexicon-zh.txt"];
    private readonly WorkerOptions options;
    private readonly string fingerprint;
    private OfflineTts? model;
    private HashSet<string>? englishWords;
    private HashSet<string>? chineseCharacters;
    internal string Fingerprint => fingerprint;

    public KokoroSynthesis(WorkerOptions options)
    {
        this.options = options;
        var files = ModelFiles.Select(name =>
        {
            string path = Path.Combine(options.ModelDirectory, name);
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length == 0) throw new UnavailableModelResource(path);
                return new { name, length = file.Length, sha256 = Convert.ToHexString(SHA256.HashData(file)) };
            }
            catch (FileNotFoundException) { throw new UnavailableModelResource(path); }
            catch (DirectoryNotFoundException) { throw new UnavailableModelResource(path); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            { throw new UnavailableModelResource(path, ex); }
        }).ToArray();
        // Stable content keys bind the text, selected voice, tokenizer/lexicons,
        // synthesis settings and engine. Moving the same model does not invalidate cache.
        fingerprint = HashText(JsonSerializer.Serialize(new
        {
            schema = 1, engine = "sherpa-onnx-2.0.1", preset = "kokoro-multi-lang-v1_1",
            options.Voice, speakerId = 36, speed = 1.0f, options.Threads, files
        }));
    }

    public (string Path, bool CacheHit) Generate(string text, Action? charge = null, bool reuse = true)
    {
        string key = CacheKey(text);
        string path = Path.Combine(options.CacheDirectory, key + ".wav");
        string metadataPath = Path.Combine(options.CacheDirectory, key + ".json");
        if (reuse && IsCached(path, metadataPath, key)) return (path, true);
        if (model is null)
        {
            var config = new OfflineTtsConfig();
            config.Model.Kokoro.Model = Resource("model.onnx");
            config.Model.Kokoro.Voices = Resource("voices.bin");
            config.Model.Kokoro.Tokens = Resource("tokens.txt");
            config.Model.Kokoro.Lexicon = Resource("lexicon-us-en.txt") + "," + Resource("lexicon-zh.txt");
            config.Model.NumThreads = options.Threads;
            config.Model.Provider = "cpu";
            model = new OfflineTts(config);
        }
        Directory.CreateDirectory(options.CacheDirectory);
        charge?.Invoke();
        var audio = model.Generate(text, 1.0f, 36);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp.wav";
        string temporaryMetadata = metadataPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var samples = audio.Samples;
            if (audio.SampleRate != 24000 || samples.Length is 0 or > (PcmAudio.MaximumWaveBytes - 44) / 2)
                throw new InvalidDataException("Synthesizer returned invalid audio samples.");
            // Write through .NET so Windows long paths work for both dotnet and the bundled launcher.
            var pcm = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                float sample = samples[i];
                if (!float.IsFinite(sample)) throw new InvalidDataException("Synthesizer returned a non-finite audio sample.");
                short quantized = (short)(Math.Clamp(sample, -1f, 1f) * short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), quantized);
            }
            PcmAudio.Write(temporary, pcm);
            var entry = new CacheEntry(key, fingerprint, text, options.Voice, 36, SpeechPackFormat.HashFile(temporary));
            File.WriteAllText(temporaryMetadata, JsonSerializer.Serialize(entry), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
            File.Move(temporaryMetadata, metadataPath, overwrite: true);
            return (path, false);
        }
        finally
        {
            audio.Dispose();
            // These are unique files created by this request in the configured cache.
            if (File.Exists(temporary)) File.Delete(temporary);
            if (File.Exists(temporaryMetadata)) File.Delete(temporaryMetadata);
        }
    }

    internal bool CanSpeak(string text)
    {
        if (FindCached(text) is not null) return true;
        if (englishWords is null || chineseCharacters is null)
        {
            var phones = File.ReadLines(Resource("tokens.txt"))
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(fields => fields.Length == 2).Select(fields => fields[0]).ToHashSet(StringComparer.Ordinal);
            englishWords = Lexicon("lexicon-us-en.txt", phones);
            chineseCharacters = Lexicon("lexicon-zh.txt", phones);
        }
        string normalized = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        foreach (var unit in System.Text.RegularExpressions.Regex.EnumerateMatches(
            normalized, @"[a-z]+(?:'[a-z]+)*|[0-9]+|\S"))
        {
            var word = normalized.Substring(unit.Index, unit.Length);
            if (word.All(char.IsAsciiDigit) || englishWords.Contains(word) || chineseCharacters.Contains(word)) continue;
            if (word.Length == 1 && word[0] is '-' or '·' or '、' or '.' or '\'') continue;
            return false;
        }
        return true;
    }

    private HashSet<string> Lexicon(string name, HashSet<string> phones) => File.ReadLines(Resource(name))
        .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Where(fields => fields.Length > 1 && fields.Skip(1).All(phones.Contains))
        .Select(fields => fields[0].ToLowerInvariant())
        .ToHashSet(StringComparer.Ordinal);

    internal string? FindCached(string text)
    {
        string key = CacheKey(text);
        string path = Path.Combine(options.CacheDirectory, key + ".wav");
        return IsCached(path, Path.ChangeExtension(path, ".json"), key) ? path : null;
    }

    private string CacheKey(string text) => HashText(JsonSerializer.Serialize(new { fingerprint, text }));

    private bool IsCached(string path, string metadataPath, string key)
    {
        try
        {
            if (!File.Exists(metadataPath) || new FileInfo(metadataPath).Length > 16384) return false;
            var entry = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(metadataPath));
            if (entry is null || entry.Key != key || entry.Fingerprint != fingerprint) return false;
            SpeechPackFormat.VerifyWave(path, entry.Sha256);
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private string Resource(string name) => Path.Combine(options.ModelDirectory, name);
    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public void Dispose() => model?.Dispose();
    private sealed record CacheEntry(string Key, string Fingerprint, string Text, string Voice, int SpeakerId, string Sha256);
}
