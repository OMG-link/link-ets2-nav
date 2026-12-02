using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;

#if SPEECH_PACK_TOOL
namespace LinkEts2Nav.SpeechProtocol;
#else
namespace LinkEts2Nav.Core;
#endif

public abstract class SpeechPart
{
    public abstract string Text { get; }
}

public abstract class FixedSpeechText : SpeechPart
{
    protected FixedSpeechText(string text)
    {
        SpeechTemplate.ValidatePart(text);
        Text = text;
    }

    public sealed override string Text { get; }
    public string Id => GetType().Name;
    public string AudioKey => "v2/fixed/" + Id + "/" + Text;
}

public abstract class VariableSpeech : SpeechPart
{
    protected VariableSpeech(string prefix, string value, string suffix)
    {
        SpeechTemplate.ValidatePart(prefix + value + suffix);
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A speech value must be present.", nameof(value));
        Prefix = prefix;
        Suffix = suffix;
        Value = value;
        Text = prefix + value + suffix;
    }

    internal string Prefix { get; }
    internal string Suffix { get; }
    public string Value { get; }
    public sealed override string Text { get; }
    public string AudioKey => "v2/value/" + Text;
    internal abstract VariableSpeech WithValue(string value);
}

public abstract class PlaceSpeechValue(string prefix, string value, string suffix) : VariableSpeech(prefix, value, suffix);

public sealed class SpeechComma : SpeechPart
{
    public static SpeechComma Instance { get; } = new();
    public override string Text => "，";
    private SpeechComma() { }
}

public sealed record SpeechTemplateUse(string TemplateId, string Arguments)
{
    [JsonIgnore]
    public SpeechTemplate Template => SpeechCatalog.Template(TemplateId);

    public IReadOnlyList<SpeechPart> Resolve() => Template.Resolve(Arguments);
}

public abstract class SpeechTemplate
{
    protected SpeechTemplate(SpeechPart[] parts, bool[] variable, string end = "。")
    {
        if (parts.Length == 0 || parts.Length != variable.Length || parts.Where((part, index) =>
            part is SpeechComma && variable[index] || part is VariableSpeech && !variable[index]).Any())
            throw new ArgumentException("Invalid speech template parts and variable positions.");
        Parts = Array.AsReadOnly((SpeechPart[])parts.Clone());
        Variable = Array.AsReadOnly((bool[])variable.Clone());
        End = end;
    }

    internal virtual bool AllowsAlternativePart(int index) => false;

    public string Id => GetType().Name;
    public ReadOnlyCollection<SpeechPart> Parts { get; }
    public ReadOnlyCollection<bool> Variable { get; }
    public string End { get; }
    public string Example => Render(Parts);
    public bool IsSingleFixed => Parts.Count == 1 && !Variable[0] && Parts[0] is FixedSpeechText;
    public bool IsDynamic => Variable.Contains(true);
    public string ClipKey(int index) => "v2/template/" + Id + "/" + index + "/" + Parts[index].Text;
    public string Render(IEnumerable<SpeechPart> parts) => string.Concat(parts.Select(part => part.Text)) + End;

    public SpeechUtterance Create(params SpeechPart[] replacements)
    {
        if (replacements.Length != Variable.Count(marked => marked))
            throw new ArgumentException("Wrong number of speech template arguments.", nameof(replacements));
        var values = new List<string>(replacements.Length);
        int next = 0;
        var parts = Parts.Select((part, index) =>
        {
            if (!Variable[index]) return part;
            var replacement = replacements[next++];
            switch (part, replacement)
            {
                case (_, VariableSpeech alternative) when AllowsAlternativePart(index):
                    values.Add(alternative.GetType().Name + "\0" + alternative.Value);
                    break;
                case (_, FixedSpeechText fixedText) when (part is FixedSpeechText || AllowsAlternativePart(index)) &&
                    ReferenceEquals(SpeechCatalog.Fixed(fixedText.Id), fixedText):
                    values.Add(fixedText.Id);
                    break;
                case (VariableSpeech example, VariableSpeech value) when example.GetType() == value.GetType():
                    values.Add(value.Value);
                    break;
                default:
                    throw new ArgumentException($"Invalid replacement for {Id} position {index}.", nameof(replacements));
            }
            return replacement;
        }).ToArray();
        return new(Render(parts), new(Template: new(Id, JsonSerializer.Serialize(values))));
    }

    internal IReadOnlyList<SpeechPart> Resolve(string serialized)
    {
        var values = JsonSerializer.Deserialize<string[]>(serialized);
        if (values is null || values.Length != Variable.Count(marked => marked) || values.Any(value => value is null))
            throw new InvalidDataException($"Invalid arguments for speech template {Id}.");
        int next = 0;
        return Parts.Select((part, index) =>
        {
            if (!Variable[index]) return part;
            string value = values[next++];
            if (AllowsAlternativePart(index)) return SpeechCatalog.ResolvePart(value);
            return part switch
            {
                FixedSpeechText => SpeechCatalog.Fixed(value),
                VariableSpeech variable => variable.WithValue(value),
                _ => throw new InvalidDataException($"Invalid variable position in speech template {Id}.")
            };
        }).ToArray();
    }

    internal static void ValidatePart(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Any(c => c is ',' or '，' or '。' || char.IsControl(c)))
            throw new ArgumentException("Speech parts must be nonempty and free of commas, sentence punctuation and control characters.");
    }
}

public static partial class SpeechCatalog
{
    private static partial SpeechTemplate[] CreateTemplates();
    private static partial FixedSpeechText[] CreateFixedTexts();

    public static IReadOnlyList<SpeechTemplate> Templates { get; } = Array.AsReadOnly(CreateTemplates());
    public static IReadOnlyList<FixedSpeechText> FixedTexts { get; } = Array.AsReadOnly(CreateFixedTexts());
    private static readonly Dictionary<string, SpeechTemplate> ByTemplateId = Templates.ToDictionary(template => template.Id, StringComparer.Ordinal);
    private static readonly Dictionary<string, FixedSpeechText> ByFixedId = FixedTexts.ToDictionary(text => text.Id, StringComparer.Ordinal);

    internal static IReadOnlyList<VariableSpeech> Values { get; } = Templates
        .SelectMany(template => template.Parts.OfType<VariableSpeech>())
        .DistinctBy(value => value.GetType()).ToArray();

    internal static SpeechPart ResolvePart(string key)
    {
        int separator = key.IndexOf('\0');
        if (separator < 0) return Fixed(key);
        var prototype = Values.SingleOrDefault(value => value.GetType().Name == key[..separator])
            ?? throw new InvalidDataException($"Unknown variable speech part {key[..separator]}.");
        return prototype.WithValue(key[(separator + 1)..]);
    }

    public static SpeechTemplate Template(string id) => ByTemplateId.TryGetValue(id, out var template)
        ? template : throw new InvalidDataException($"Unknown speech template {id}.");

    public static FixedSpeechText Fixed(string id) => ByFixedId.TryGetValue(id, out var text)
        ? text : throw new InvalidDataException($"Unknown fixed speech text {id}.");
}
