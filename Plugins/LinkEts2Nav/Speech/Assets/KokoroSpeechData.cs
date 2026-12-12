using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

#if SPEECH_PACK_TOOL
namespace LinkEts2Nav.Speech;
#else
namespace LinkEts2Nav.Runtime.SpeechFiles;
#endif

internal sealed class UnavailableModelResource(string path, Exception? readError = null)
    : Exception(readError?.Message ?? "Required model resource missing or empty: " + path, readError)
{
    internal string ResourcePath { get; } = path;
}

internal sealed class KokoroSpeechData(string modelDirectory, string voice, int threads)
{
    private static readonly string[] ModelFiles =
        ["model.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt", "lexicon-zh.txt"];

    internal string Fingerprint { get; } = ModelFingerprint(modelDirectory, voice, threads);

    private static string ModelFingerprint(string directory, string voice, int threads)
    {
        var files = ModelFiles.Select(name =>
        {
            string path = Path.Combine(directory, name);
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length == 0) throw new UnavailableModelResource(path);
                return new { name, length = file.Length, sha256 = Convert.ToHexString(SHA256.HashData(file)) };
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            { throw new UnavailableModelResource(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw new UnavailableModelResource(path, error); }
        }).ToArray();
        return HashText(JsonSerializer.Serialize(new
        {
            schema = 1, engine = "sherpa-onnx-2.0.1", preset = "kokoro-multi-lang-v1_1",
            Voice = voice, speakerId = 36, speed = 1.0f, Threads = threads, files
        }));
    }

    internal string Resource(string name) => Path.Combine(modelDirectory, name);
    internal string CacheKey(string text) => HashText(JsonSerializer.Serialize(new { fingerprint = Fingerprint, text }));

    internal string? ReadCachedText(string wavePath, string metadataPath)
    {
        try
        {
            if (!File.Exists(metadataPath)) return null;
            using var metadata = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (metadata.Length > 16384) return null;
            var entry = JsonSerializer.Deserialize<CacheEntry>(metadata);
            if (entry is null || string.IsNullOrEmpty(entry.Text) || entry.Fingerprint != Fingerprint
                || entry.Key != Path.GetFileNameWithoutExtension(wavePath) || entry.Key != CacheKey(entry.Text))
                return null;
            using var wave = new FileStream(wavePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            SpeechPackFormat.Verify(wave, entry.Sha256);
            return entry.Text;
        }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return null; }
    }

    internal KokoroPronunciation ReadPronunciation()
    {
        var phones = File.ReadLines(Resource("tokens.txt"))
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length == 2).Select(fields => fields[0]).ToHashSet(StringComparer.Ordinal);
        return new(Lexicon("lexicon-us-en.txt").Concat(Lexicon("lexicon-zh.txt")).ToFrozenSet(StringComparer.Ordinal));

        IEnumerable<string> Lexicon(string name) => File.ReadLines(Resource(name))
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length > 1 && fields.Skip(1).All(phones.Contains))
            .Select(fields => fields[0].ToLowerInvariant());
    }

    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal sealed record CacheEntry(string Key, string Fingerprint, string Text, string Voice, int SpeakerId, string Sha256);
}

internal sealed class KokoroPronunciation(FrozenSet<string> vocabulary)
{
    internal bool CanSpeak(string text)
    {
        string normalized = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        foreach (var unit in Regex.EnumerateMatches(normalized, @"[a-z]+(?:'[a-z]+)*|[0-9]+|\S"))
        {
            var word = normalized.Substring(unit.Index, unit.Length);
            if (word.All(char.IsAsciiDigit) || vocabulary.Contains(word)) continue;
            if (word.Length == 1 && word[0] is '-' or '·' or '、' or '.' or '\'') continue;
            return false;
        }
        return true;
    }
}
