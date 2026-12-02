using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal static class TemplateSpeechJobs
{
    internal static IEnumerable<V1SpeechJob> Catalog()
    {
        foreach (var template in SpeechCatalog.Templates)
        {
            if (template.IsSingleFixed)
            {
                yield return Whole(template.Example);
                continue;
            }
            int start = 0;
            string source = template.Example;
            string[] examples = template.Parts.Where((_, i) => template.Variable[i]).Select(part => part.Text).ToArray();
            for (int i = 0; i < template.Parts.Count; i++)
            {
                var part = template.Parts[i];
                if (!template.Variable[i] && part is FixedSpeechText fixedText)
                    yield return new(template.ClipKey(i), fixedText.Text,
                        new(fixedText.Text, source, examples, start, start + fixedText.Text.Length))
                    { CarrierGroup = template.Id };
                start += part.Text.Length;
            }
        }
        foreach (var fixedText in SpeechCatalog.FixedTexts)
            yield return new(fixedText.AudioKey, fixedText.Text, null);
    }

    internal static IEnumerable<V1SpeechJob> Dynamic(string text, SpeechTemplateUse use)
    {
        var parts = use.Resolve();
        if (use.Template.Render(parts) != text) throw new InvalidDataException("Sampled wording does not match its template.");
        if (!use.Template.IsDynamic) yield break;
        yield return Whole(text);
        foreach (var value in parts.OfType<VariableSpeech>())
            yield return new(value.AudioKey, value.Text, null);
    }

    internal static bool IsCut(string key) => key.StartsWith("v2/template/", StringComparison.Ordinal);
    private static V1SpeechJob Whole(string text) => new(text, text, null);
}
