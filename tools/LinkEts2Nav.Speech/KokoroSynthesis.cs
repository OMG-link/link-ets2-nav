using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using SherpaOnnx;

namespace LinkEts2Nav.Speech;

internal sealed class KokoroSynthesis(WorkerOptions options) : IDisposable
{
    private readonly KokoroSpeechData data = new(options.ModelDirectory, options.Voice, options.Threads);
    private OfflineTts? model;
    private KokoroPronunciation? pronunciation;
    internal string Fingerprint => data.Fingerprint;

    public (string Path, bool CacheHit) Generate(string text, Action? charge = null, bool reuse = true)
    {
        string key = data.CacheKey(text);
        string path = Path.Combine(options.CacheDirectory, key + ".wav");
        string metadataPath = Path.Combine(options.CacheDirectory, key + ".json");
        if (reuse && data.ReadCachedText(path, metadataPath) == text) return (path, true);
        if (model is null)
        {
            var config = new OfflineTtsConfig();
            config.Model.Kokoro.Model = data.Resource("model.onnx");
            config.Model.Kokoro.Voices = data.Resource("voices.bin");
            config.Model.Kokoro.Tokens = data.Resource("tokens.txt");
            config.Model.Kokoro.Lexicon = data.Resource("lexicon-us-en.txt") + "," + data.Resource("lexicon-zh.txt");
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
            var entry = new KokoroSpeechData.CacheEntry(key, Fingerprint, text, options.Voice, 36, SpeechPackFormat.HashFile(temporary));
            File.WriteAllText(temporaryMetadata, JsonSerializer.Serialize(entry), new UTF8Encoding(false));
            PublishCacheFile(temporary, path);
            PublishCacheFile(temporaryMetadata, metadataPath);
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

    internal bool CanSpeak(string text) =>
        FindCached(text) is not null || (pronunciation ??= data.ReadPronunciation()).CanSpeak(text);

    internal static void PublishCacheFile(string source, string destination)
    {
        for (int delay = 10; ; delay *= 2)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && delay <= 320
                && (error is IOException or UnauthorizedAccessException)
                && (error.HResult & 0xffff) is 5 or 32 or 33)
            {
                Thread.Sleep(delay);
            }
        }
    }

    internal string? FindCached(string text)
    {
        string path = Path.Combine(options.CacheDirectory, data.CacheKey(text) + ".wav");
        return data.ReadCachedText(path, Path.ChangeExtension(path, ".json")) == text ? path : null;
    }

    public void Dispose() => model?.Dispose();
}
