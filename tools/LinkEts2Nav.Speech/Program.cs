using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinkEts2Nav.Speech;
using LinkEts2Nav.SpeechProtocol;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
if (args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("Replay V1: --replay-speech-v1 --routes JSON --output JSON [--listening-dir DIR] followed by worker options.");
    Console.WriteLine("Usage: LinkEts2Nav.Speech (--model-dir DIR | --prepared-only) --cache-dir DIR [--voice zf_067] [--threads 2] [--pack-dir DIR]");
    Console.WriteLine("Reads UTF-8 JSON lines {\"id\":\"request-id\",\"text\":\"完整短句\"} from stdin, in order.");
    Console.WriteLine("Writes {id,path,cacheHit,error} JSON lines. Unavailable model inputs return missingModelResource and read failures also set modelResourceUnreadable.");
    Console.WriteLine("In --prepared-only mode an uncovered cue returns preparedSpeechUnavailable and the next cue can play.");
    Console.WriteLine("Kokoro multi-lang v1.1-zh preset: zf_067 = speaker 36, speed 1.0, CPU only.");
    Console.WriteLine("Export provider-neutral jobs: --export-jobs --output FILE [--texts UTF8_FILE] [--kind fixed|city-names].");
    Console.WriteLine("Prepare missing names: --prepare-name-jobs --texts UTF8_FILE [--texts UTF8_FILE] --output FILE [--pack CityNames_DIR].");
    Console.WriteLine("Context fragments: --export-context-jobs --output DIR [--plan FILE]; --generate-context-pack --keys FILE --output DIR [--plan FILE] [--cache DIR]; --slice-context-pack --carriers DIR --output DIR [--plan FILE].");
    Console.WriteLine("Import external WAVs: --import-pack --jobs FILE --input DIR --output DIR [--model NAME] [--voice NAME].");
    Console.WriteLine("Journey recordings: --export-journey-jobs --output FILE [--texts JOURNEY_LINES]; --generate-journey-pack --model-dir DIR --cache-dir DIR --output PACK/Journey [--texts JOURNEY_LINES] [--voice zf_067] [--threads 2].");
    Console.WriteLine("Generate cloud pack: --generate-pack --keys FILE --output DIR [--texts UTF8_FILE] (explicit network calls, billed by provider).");
    Console.WriteLine("Generate city-name fragments: --generate-city-names --keys FILE --output DIR --texts UTF8_FILE.");
    Console.WriteLine("No playback or model downloads. EOF exits 0; startup errors exit 2; request errors keep the worker alive.");
    return 0;
}

var json = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
};
try
{
    if (args.Length > 0 && args[0] == "--replay-speech-v1") return V1SpeechReplay.Run(args);
    if (args.Length > 0 && args[0] is "--export-journey-jobs" or "--generate-journey-pack") return await JourneySpeechJobs.RunAsync(args);
    if (args.Length > 0 && args[0] is "--export-context-jobs" or "--generate-context-pack" or "--slice-context-pack") return await ContextualSpeech.RunAsync(args);
    if (args.Length > 0 && args[0] == "--prepare-name-jobs") return await NameSpeechJobs.RunAsync(args);
    if (args is [LinkEts2Nav.SpeechProtocol.GenerationJob.Mode]) return await PopularSpeechPack.RunWorkerAsync();
    if (args.Length > 0 && args[0] is "--export-jobs" or "--import-pack") return await SpeechPackCommands.RunAsync(args);
    if (args.Length > 0 && args[0] is "--generate-pack" or "--generate-city-names") return await QwenPackGenerator.RunAsync(args);
    var options = WorkerOptions.Parse(args);
    var pack = new SpeechPack(options.PackDirectory, options.CacheDirectory);
    KokoroSynthesis? synthesis = null;
    try
    {
        while (true)
        {
            string? id = null;
            try
            {
                var line = Protocol.ReadLine(Console.In);
                if (line is null) break;
                var request = JsonSerializer.Deserialize<Request>(line, json)
                    ?? throw new InvalidDataException("Request must be a JSON object.");
                id = request.Id;
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl))
                    throw new InvalidDataException("Request id must contain 1-128 printable characters.");
                if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 2048)
                    throw new InvalidDataException("Text must contain 1-2048 characters.");
                string text=request.Structured?request.Text:request.Text.Trim().Normalize(NormalizationForm.FormC);
                var content=request.Structured?request.Content:SpeechPack.LegacyContent(text);
                var utterance = new SpeechUtterance(text, content);
                if (request.CheckNames && !pack.CanSpeakNames(utterance, CanSynthesize))
                {
                    Write(new Response(id, null, false, null, NameUnavailable: true));
                    continue;
                }
                var result = pack.Render(utterance, Local, options.PreparedSpeechOnly);
                Write(new Response(id,result.Path,result.CacheHit,null,SpokenText:result.SpokenText,AudioSource:result.Source));
            }
            catch (PreparedSpeechUnavailableException ex)
            {
                Write(new Response(id, null, false, ex.Message, PreparedSpeechUnavailable: true));
            }
            catch (UnavailableModelResource ex)
            {
                // Older plugins recognize this path and keep playing recordings and warning tones.
                Write(new Response(id, null, false, ex.Message, ex.ResourcePath, ex.InnerException is null ? null : true));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Console.Error.WriteLine("Speech request failed: " + ex.Message);
                Write(new Response(id, null, false, ex.Message));
            }
        }

        bool CanSynthesize(string text)
        {
            if (options.PreparedSpeechOnly) return false;
            try { return (synthesis ??= new(options)).CanSpeak(text); }
            catch (UnavailableModelResource) { return false; }
        }

        (string Path, bool CacheHit) Local(string text)
        {
            if (options.PreparedSpeechOnly) throw new PreparedSpeechUnavailableException();
            return (synthesis ??= new(options)).Generate(text);
        }
    }
    finally { synthesis?.Dispose(); }
    return 0;
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    Console.Error.WriteLine("Speech worker startup failed: " + ex.Message);
    return 2;
}

void Write(Response response)
{
    Console.WriteLine(JsonSerializer.Serialize(response, json));
    Console.Out.Flush();
}

internal sealed record Request(string Id, string Text, bool Structured=false, SpeechContent? Content=null, bool CheckNames=false);
internal sealed record Response(string? Id, string? Path, bool CacheHit, string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MissingModelResource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ModelResourceUnreadable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PreparedSpeechUnavailable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SpokenText = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpeechAudioSource? AudioSource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NameUnavailable = null);
