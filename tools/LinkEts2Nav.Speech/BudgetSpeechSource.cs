using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal sealed class BudgetSpeechSource : IDisposable
{
    private readonly KokoroSynthesis? local;
    private readonly SpeechApi? api;
    private readonly HttpClient? client;
    private readonly string? qwenKey;
    internal string Profile { get; }
    internal bool SupportsCuts => qwenKey is not null;

    internal BudgetSpeechSource(GenerationJob job)
    {
        if (job.UseQwen)
        {
            if (job.Model != QwenPackGenerator.Model || job.Voice != QwenPackGenerator.Voice ||
                string.IsNullOrWhiteSpace(job.ApiKey) || job.ApiKey.Any(char.IsControl))
                throw new PackGenerationException("auth");
            qwenKey = job.ApiKey;
            Profile = QwenPackGenerator.Model + "/" + QwenPackGenerator.Voice;
        }
        else if (job.LocalModelDirectory is { } model)
        {
            if (job.Voice != "zf_067" || job.LocalThreads is < 1 or > 8) throw new PackGenerationException("local-model");
            local = new(new(model, job.LocalCacheDirectory ?? Path.Combine(job.CacheDirectory, "Kokoro"), job.Voice, job.LocalThreads, null));
            Profile = local.Fingerprint;
        }
        else
        {
            api = SpeechApi.Create(job);
            client = new(new HttpClientHandler { AllowAutoRedirect = false }) { MaxResponseContentBufferSize = PcmAudio.MaximumWaveBytes };
            Profile = api.Profile;
        }
    }

    public byte[]? ReadCached(string text) => local?.FindCached(text) is {} path ? PcmAudio.Read(path) : null;

    public async Task<V1SpeechGeneration.Carrier> SynthesizeAsync(string text, bool cut, Action charge, CancellationToken token)
    {
        if (qwenKey is not null) return await QwenPackGenerator.RecordAsync(qwenKey, text, cut, charge, token);
        if (cut) throw new InvalidOperationException("The selected settings source cannot return verified cut points.");
        token.ThrowIfCancellationRequested();
        if (local is not null) return new(PcmAudio.Read(local.Generate(text, charge).Path), null);
        charge();
        return new(await api!.GenerateAsync(client!, text, token), null);
    }

    public void Dispose() { client?.Dispose(); local?.Dispose(); }
}
