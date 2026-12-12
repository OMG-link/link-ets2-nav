#if SPEECH_PACK_TOOL
namespace LinkEts2Nav.SpeechProtocol;
#else
namespace LinkEts2Nav.Core;
#endif

/// <summary>Rendered wording and the original content needed to assemble its audio.</summary>
public sealed record SpeechUtterance(string Text, SpeechContent? Content = null)
{
    internal bool HasYardName => Content?.Names?.YardNames().Any() == true ||
        Content?.Template?.Descendants().Any(part => part is SpeechValues.CompanyName) == true;

    internal SpeechUtterance AudioKey
    {
        get
        {
            var content = Content;
            if (content?.Journey is { } journey)
                content = content with { Journey = journey with { WorldMeters = 0, RealSeconds = 0 } };
#if !SPEECH_PACK_TOOL
            if (content?.PlaceName is not null) content = content with { PlaceName = null };
#endif
            return ReferenceEquals(Content, content) ? this : this with { Content = content };
        }
    }
}

public sealed record SpeechContent(NamedSpeech? Names = null, JourneySpeech? Journey = null, CameraSpeech? Camera = null,
    SpeechTemplateUse? Template = null)
{
#if !SPEECH_PACK_TOOL
    internal PlaceNameWording? PlaceName { get; init; }
#endif
}

#if !SPEECH_PACK_TOOL
internal sealed record PlaceNameWording(string Raw, bool Company);
#endif

public sealed record NamedSpeech(string Prefix, string First, string Suffix, string GenericText,
    string? Bridge = null, string? Second = null)
{
    public NamedSpeech? Following { get; init; }
    public bool AllowRecordedFallback { get; init; }

    internal IEnumerable<SpeechValues.CompanyName> YardNames()
    {
        // Legacy speech stores the bare name separately from the yard suffix.
        for (NamedSpeech? names = this; names is not null; names = names.Following)
            if (names.Suffix.StartsWith("货场", StringComparison.Ordinal))
                yield return new SpeechValues.CompanyName(names.First);
    }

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

public enum SpeechAudioSource { Recording, RecordedFragments, Hybrid, LocalSynthesis, RecordedFallback }

public static class SpeechFallbackCatalog
{
    public static IReadOnlyList<string> Texts { get; } = Array.AsReadOnly(new[]
    {
        "即将进入城区，请注意减速慢行。",
        "进入码头，按导航方向乘坐轮渡。",
        "到达目的地。",
        "到达目的地附近，导航结束。"
    });
}

#if !SPEECH_PACK_TOOL
internal static class NamedSpeechWording
{
    // The producer supplies the exact phrase it rendered and the independent
    // generic wording. Prefixes retain distance, turns and adjacent actions.
    internal static SpeechContent? Bind(string text, string before, string name,
        string after, string generic, string? bridge = null, string? second = null, bool allowRecordedFallback = false)
    {
        string phrase=before+name+bridge+second+after;
        int at=text.IndexOf(phrase,StringComparison.Ordinal);
        if(at<0)return null;
        string prefix=text[..at], suffix=text[(at+phrase.Length)..];
        return new(Names:new(prefix+before,name,after+suffix,prefix+generic+suffix,bridge,second)
            { AllowRecordedFallback = allowRecordedFallback });
    }
}
#endif
