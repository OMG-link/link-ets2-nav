using System.Text.Json;

namespace LinkEts2Nav.Speech;

internal sealed record ContextClipProvenance(string Key, ContextFragment Fragment, string RecordingPlanId,
    string Model, string Voice, ContextSlice Slice, int SourceSamples, string SourcePcmSha256)
{
    public string? Profile { get; init; }
    public string? WavSha256 { get; init; }
}
internal sealed record ContextClip(byte[] Samples, ContextClipProvenance Provenance);

/// <summary>Stores verified cut WAVs and their provenance. Carrier PCM is never written here.</summary>
internal sealed class ContextClipCache(string directory, string model, string voice)
{
    private sealed record Proof(ContextClipProvenance Provenance, string WavSha256);
    private sealed record Metadata(Proof Proof, string ProofSha256);

    private string PathFor(string key, ContextFragment fragment) => Path.Combine(directory,
        Digest(new { key, fragment, model, voice }) + ".wav");

    private static string Digest<T>(T data) => SpeechPack.Hash(JsonSerializer.SerializeToUtf8Bytes(data));

    internal ContextClip? Read(string key, ContextFragment fragment)
    {
        string path = PathFor(key, fragment);
        try
        {
            var metadata = JsonSerializer.Deserialize<Metadata>(File.ReadAllText(path + ".json"));
            if (metadata?.Proof?.Provenance is not {} provenance ||
                Digest(metadata.Proof) != metadata.ProofSha256 ||
                provenance.Key != key || provenance.Fragment is null || Digest(provenance.Fragment) != Digest(fragment) ||
                provenance.Model != model || provenance.Voice != voice ||
                !Hash(provenance.RecordingPlanId) || !Hash(provenance.SourcePcmSha256) ||
                provenance.Slice is not { Method: "qwen-word-timestamps", StartSample: >= 0 } slice ||
                slice.EndSample <= slice.StartSample || slice.EndSample > provenance.SourceSamples)
                return null;
            using var wav = File.OpenRead(path);
            SpeechPackFormat.Verify(wav, metadata.Proof.WavSha256);
            wav.Position = 0;
            byte[] samples = PcmAudio.Read(wav);
            return samples.Length / 2 == slice.EndSample - slice.StartSample ? new(samples, provenance) : null;
        }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return null; }
    }

    internal ContextClip Cut(string key, ContextFragment fragment, string planId,
        byte[] carrier, ContextTimestamps? timing)
    {
        try
        {
            if (carrier.Length == 0 || carrier.Length % 2 != 0)
                throw new InvalidDataException("The dedicated recording returned invalid PCM samples.");
            if (fragment.StartChar < 0 || fragment.EndChar <= fragment.StartChar ||
                fragment.EndChar > fragment.CarrierText.Length ||
                (fragment.StartChar == 0 && fragment.EndChar == fragment.CarrierText.Length) ||
                fragment.CarrierText[fragment.StartChar..fragment.EndChar] != fragment.Text)
                throw new InvalidDataException("The target must match a proper fragment of its registered source.");
            var slice = ContextualSpeech.Locate(fragment, timing ??
                throw new InvalidDataException("The dedicated recording returned no word alignment."), carrier,
                voicedOnly: TemplateSpeechJobs.IsCut(key));
            return new(carrier[(slice.StartSample * 2)..(slice.EndSample * 2)],
                new(key, fragment, planId, model, voice, slice, carrier.Length / 2, timing.PcmSha256));
        }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
        {
            var failure = new InvalidDataException(
                $"Cannot verify fragment {key} ({fragment.StartChar}-{fragment.EndChar}) in {fragment.CarrierText}. {error.Message}", error);
            failure.Data["SpeechFragment"] = key;
            throw failure;
        }
    }

    internal void Save(ContextClip clip)
    {
        string path = PathFor(clip.Provenance.Key, clip.Provenance.Fragment);
        string metadata = path + ".json";
        string suffix = "." + Guid.NewGuid().ToString("N") + ".tmp";
        string temporaryWav = path + suffix, temporaryMetadata = metadata + suffix;
        try
        {
            PcmAudio.Write(temporaryWav, clip.Samples);
            string checksum = SpeechPackFormat.HashFile(temporaryWav);
            SpeechPackFormat.VerifyWave(temporaryWav, checksum);
            var proof = new Proof(clip.Provenance, checksum);
            File.WriteAllText(temporaryMetadata, JsonSerializer.Serialize(new Metadata(proof, Digest(proof))));
            File.Move(temporaryWav, path, overwrite: true);
            File.Move(temporaryMetadata, metadata, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryWav)) File.Delete(temporaryWav);
            if (File.Exists(temporaryMetadata)) File.Delete(temporaryMetadata);
        }
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
