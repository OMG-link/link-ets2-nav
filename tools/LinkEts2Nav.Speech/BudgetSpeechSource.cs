using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal sealed class BudgetSpeechSource : IDisposable
{
    private readonly GenerationJob job;
    private readonly KokoroSynthesis? local;
    private readonly SpeechApi? api;
    private readonly HttpClient? client;
    private readonly Func<Task<string>>? getQwenKey;
    private string? qwenKey;
    private readonly string? scratch;
    internal string Profile { get; }
    internal bool SupportsCuts => job.UseQwen;

    internal BudgetSpeechSource(GenerationJob job, Func<Task<string>>? getQwenKey = null)
    {
        this.job = job;
        this.getQwenKey = getQwenKey;
        if (job.UseQwen)
        {
            if (job.Model != QwenPackGenerator.Model || job.Voice != QwenPackGenerator.Voice ||
                job.ApiKey is {} key && (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl)))
                throw new PackGenerationException("auth");
            qwenKey = job.ApiKey;
            Profile = QwenPackGenerator.Profile;
        }
        else if (job.LocalModelDirectory is { } model)
        {
            if (job.Voice != "zf_067" || job.LocalThreads is < 1 or > 8) throw new PackGenerationException("local-model");
            scratch = Path.Combine(job.HostDirectory, "Cache", "LinkEts2Nav", "SpeechPackGeneration", Guid.NewGuid().ToString("N"));
            local = new(new(model, scratch, job.Voice, job.LocalThreads, null));
            Profile = local.Fingerprint;
        }
        else
        {
            api = SpeechApi.Create(job);
            client = new(new HttpClientHandler { AllowAutoRedirect = false }) { MaxResponseContentBufferSize = PcmAudio.MaximumWaveBytes };
            Profile = api.Profile;
        }
    }

    public async Task<V1SpeechGeneration.Carrier> SynthesizeAsync(string text, bool cut, Action charge, CancellationToken token)
    {
        if (job.UseQwen)
        {
            qwenKey ??= getQwenKey is null ? throw new PackGenerationException("auth") : await getQwenKey();
            token.ThrowIfCancellationRequested();
            return await QwenPackGenerator.RecordAsync(qwenKey, text, cut, charge, token);
        }
        if (cut) throw new InvalidOperationException("The selected settings source cannot return verified cut points.");
        token.ThrowIfCancellationRequested();
        if (local is not null) return new(PcmAudio.Read(local.Generate(text, charge, reuse: false).Path), null);
        charge();
        return new(await api!.GenerateAsync(client!, text, token), null);
    }

    public void Dispose()
    {
        client?.Dispose();
        local?.Dispose();
        if (scratch is null || !Directory.Exists(scratch)) return;
        try { Directory.Delete(scratch, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("Temporary synthesis directory could not be removed."); }
    }
}
