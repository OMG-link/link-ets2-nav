#if SPEECH_PACK_TOOL
namespace LinkEts2Nav.SpeechProtocol;
#else
namespace LinkEts2Nav.Core;
#endif

/// <summary>Rendered wording and the original content needed to assemble its audio.</summary>
public sealed record SpeechUtterance(string Text, SpeechContent? Content = null)
{
    internal SpeechUtterance AudioKey => Content?.Journey is {} journey
        ? this with{Content=Content with{Journey=journey with{WorldMeters=0,RealSeconds=0}}}
        : this;
}

public sealed record SpeechContent(NamedSpeech? Names = null, JourneySpeech? Journey = null, CameraSpeech? Camera = null);

public sealed record NamedSpeech(string Prefix, string First, string Suffix, string GenericText,
    string? Bridge = null, string? Second = null)
{
    public NamedSpeech? Following { get; init; }

    internal IEnumerable<(string Text,bool IsName)> Parts()
    {
        yield return (Prefix,false);
        yield return (First,true);
        if(Second is {} second)
        {
            yield return (Bridge??"",false);
            yield return (second,true);
        }
        yield return (Suffix,false);
        if(Following is {} following)
            foreach(var part in following.Parts())yield return part;
    }
}

public sealed record JourneySpeech(string Heading, string DistanceNumber, bool Kilometers, string Minutes,
    double WorldMeters, double RealSeconds);

public sealed record CameraSpeech(string Carrier, string? DistanceNumber, string? SpeedNumber, int? SpeedLimitKph);

public enum SpeechAudioSource { Recording, RecordedFragments, Hybrid, LocalSynthesis }

#if !SPEECH_PACK_TOOL
internal static class NamedSpeechWording
{
    // The producer supplies the exact phrase it rendered and the independent
    // generic wording. Prefixes retain distance, turns and adjacent actions.
    internal static SpeechContent? Bind(string text, string before, string name,
        string after, string generic, string? bridge = null, string? second = null)
    {
        string phrase=before+name+bridge+second+after;
        int at=text.IndexOf(phrase,StringComparison.Ordinal);
        if(at<0)return null;
        string prefix=text[..at], suffix=text[(at+phrase.Length)..];
        return new(Names:new(prefix+before,name,after+suffix,prefix+generic+suffix,bridge,second));
    }
}
#endif
