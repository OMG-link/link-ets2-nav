using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal sealed class SpeechNameUnavailableException(string text)
    : Exception("No recording, cache entry or complete pronunciation is available for " + text);

/// <summary>Prepares and validates audio for both the navigation worker and offline replay.</summary>
internal sealed class SpeechPreparation(WorkerOptions options) : IDisposable
{
    private readonly SpeechPack pack = new(options.PackDirectory, options.CacheDirectory);
    private KokoroSynthesis? synthesis;

    internal SpeechPack.Rendered Prepare(SpeechUtterance utterance, bool originalOnly = false)
    {
        if (string.IsNullOrWhiteSpace(utterance.Text) || utterance.Text.Length > 2048)
            throw new InvalidDataException("Text must contain 1-2048 characters.");
        var audio = pack.Render(utterance, Local, options.PreparedSpeechOnly, canSpeak: CanSpeak, originalOnly: originalOnly);
        SpeechPackFormat.ValidateWave(audio.Path);
        if (originalOnly && audio.SpokenText != utterance.Text)
            throw new InvalidDataException("The prepared wording differs from the requested announcement.");
        return audio;
    }

    private (string Path, bool CacheHit) Local(string text) => (synthesis ??= new(options)).Generate(text);

    internal bool CanSpeakName(string kind, string raw)
        => SpeechCatalog.ResolvePart(kind + "\0" + raw) is PlaceSpeechValue name
            ? pack.CanSpeakName(name, CanSpeak)
            : throw new InvalidDataException("The requested speech value is not a place name.");

    private bool CanSpeak(string text)
    {
        if (options.PreparedSpeechOnly) return false;
        try { return (synthesis ??= new(options)).CanSpeak(text); }
        catch (UnavailableModelResource) { return false; }
    }

    public void Dispose() => synthesis?.Dispose();
}
