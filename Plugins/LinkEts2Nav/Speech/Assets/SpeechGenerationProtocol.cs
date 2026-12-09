#if !SPEECH_PACK_TOOL
using LinkEts2Nav.Core;
#endif

namespace LinkEts2Nav.SpeechProtocol;

internal sealed record GenerationCandidate(string Text, long PlayedCount, double PreparationMilliseconds, SpeechContent? Content = null);

// Shared by the host and its bundled worker. Credentials travel only over the parent pipe.
internal sealed record GenerationJob(string Endpoint, string Model, string Voice, string? ApiKey, string RequestTemplate,
    string AuthHeader, string AuthPrefix, GenerationCandidate[] Candidates, string OutputDirectory, string HostDirectory,
    long Budget, string? LocalModelDirectory = null, int LocalThreads = 2, bool UseQwen = false,
    string? ExistingMode = null, bool AllowUnknown = false, bool Preview = false, bool TemplateMode = false)
{
    public const string Mode = "--pack-generation-worker";
    public const string QwenModel = "qwen-audio-3.1-tts-flash";
    public const string QwenVoice = "longanhuan_v3.1";
    internal GenerationJob ConfigureSource(string source, string? localModel, string? localVoice, int threads) => source switch
    {
        "qwen" => this with { Endpoint = "", Model = QwenModel, Voice = QwenVoice, UseQwen = true,
            ApiKey = string.IsNullOrWhiteSpace(ApiKey) ? null : ApiKey },
        "local" => this with { Endpoint = "", Model = "kokoro", Voice = localVoice!, ApiKey = null,
            LocalModelDirectory = localModel, LocalThreads = threads },
        "api" => this,
        _ => throw new ArgumentException("Unknown speech synthesis source.")
    };

    public override string ToString() => nameof(GenerationJob);
}
internal sealed record TemplateHeat(string Text, SpeechTemplateUse Use, long Count);
internal sealed record SpeechSampleBatch(int Routes, TemplateHeat[] Heat);

internal sealed record GenerationReply(string Kind, int Completed = 0, string? Code = null, int? HttpStatus = null,
    int Total = 0, long Budget = 0, long IssuedUnits = 0, int WholeCount = 0, int ComposedCount = 0, string? Fragment = null,
    string? Directory = null, bool HasPack = false, bool HasUnknown = false, long PlannedUnits = 0);
