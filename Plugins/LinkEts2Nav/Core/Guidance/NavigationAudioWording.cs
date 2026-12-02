namespace LinkEts2Nav.Core.Guidance;

// Bind existing maneuver wording where route planning still exposes its instructions as strings.
internal static class NavigationAudioWording
{
    private static readonly IReadOnlyDictionary<string, FixedSpeechText> Fixed = SpeechCatalog.FixedTexts
        .DistinctBy(part => part.Text).ToDictionary(part => part.Text, StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, NavigationPhraseTemplate> Phrases = SpeechCatalog.Templates
        .OfType<NavigationPhraseTemplate>().ToDictionary(template => template.Pattern, StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, SpeechTemplate> FixedSentences = SpeechCatalog.Templates
        .Where(template => !template.IsDynamic).DistinctBy(template => template.Example)
        .ToDictionary(template => template.Example, StringComparer.Ordinal);

    internal static SpeechUtterance Bind(string text, SpeechContent? legacy = null, params string?[] instructions)
    {
        var names = legacy?.Names;
        var custom = instructions.OfType<string>().SelectMany(instruction => instruction.TrimEnd('。').Split('，'))
            .ToHashSet(StringComparer.Ordinal);
        var utterance = Resolve(text, names, custom)
            ?? throw new NavigationContractException("No speech template matches maneuver wording: " + text);
        if (names is not null)
        {
            var generic = Resolve(names.GenericText, null, custom)
                ?? throw new NavigationContractException("No speech template matches unnamed maneuver wording: " + names.GenericText);
            utterance = utterance.Or(generic);
        }
        return legacy is null ? utterance : utterance with { Content = utterance.Content! with { Names = names } };
    }

    private static SpeechUtterance? Resolve(string text, NamedSpeech? names, IReadOnlySet<string> custom)
    {
        if (FixedSentences.TryGetValue(text, out var fixedTemplate)) return fixedTemplate.Create();
        if (!text.EndsWith('。')) return null;
        var parts = new List<SpeechPart>();
        foreach (string phrase in text[..^1].Split('，'))
        {
            if (parts.Count != 0) parts.Add(SpeechComma.Instance);
            if (!AddParts(phrase, names, custom, parts)) return null;
        }

        var template = Select(parts);
        if (template is null) return null;
        return template.Create(parts.Where((part, index) => template.Variable[index]).ToArray());
    }

    private static bool AddParts(string phrase, NamedSpeech? names, IReadOnlySet<string> custom, List<SpeechPart> parts)
    {
        if (phrase.Length == 0) return false;
        // Prefer a complete natural unit. A joined phrase such as 然后五十米左转
        // has an explicit numeric part followed by the registered 左转 action.
        for (int end = phrase.Length; end > 0; end--)
        {
            if (FindPart(phrase[..end], names) is not { } part) continue;
            parts.Add(part);
            if (end == phrase.Length || AddParts(phrase[end..], names, custom, parts)) return true;
            parts.RemoveAt(parts.Count - 1);
        }
        if (!custom.Contains(phrase)) return false;
        parts.Add(new MoreSpeechValues.CustomInstruction(phrase));
        return true;
    }

    private static readonly VariableSpeech[] ValuePrototypes = SpeechCatalog.Values
        .OrderByDescending(value => value.Prefix.Length).ToArray();

    private static SpeechPart? FindPart(string phrase, NamedSpeech? names)
    {
        if (Fixed.TryGetValue(phrase, out var fixedPart)) return fixedPart;
        foreach (var prototype in ValuePrototypes)
        {
            if (phrase.Length <= prototype.Prefix.Length + prototype.Suffix.Length ||
                !phrase.StartsWith(prototype.Prefix, StringComparison.Ordinal) ||
                !phrase.EndsWith(prototype.Suffix, StringComparison.Ordinal)) continue;
            string value = phrase.Substring(prototype.Prefix.Length,
                phrase.Length - prototype.Prefix.Length - prototype.Suffix.Length);
            bool valid = prototype switch
            {
                PlaceSpeechValue => ContainsName(names, value),
                MoreSpeechValues.CustomInstruction => false,
                SpeechValues.LaneFromRight or SpeechValues.LaneFromLeft =>
                    value.Split('、').All(ordinal => ordinal.StartsWith('第') && IsNumber(ordinal[1..])),
                _ => IsNumber(value)
            };
            if (valid) return prototype.WithValue(value);
        }
        return null;
    }

    private static bool IsNumber(string value) => value.Length > 0 &&
        value.All(c => char.IsAsciiDigit(c) || JourneySpeechText.NumberSounds.Contains(c));

    private static bool ContainsName(NamedSpeech? names, string value) => names is not null &&
        (value == names.First || value == names.Second || ContainsName(names.Following, value));

    private static SpeechTemplate? Select(IReadOnlyList<SpeechPart> parts)
    {
        return parts switch
        {
            [FixedSpeechText] => SpeechTemplates.Action.Instance,
            [SpeechValues.LaneFromRight] => SpeechTemplates.RightOrdinalLane.Instance,
            [SpeechValues.LaneFromLeft] => SpeechTemplates.LeftOrdinalLane.Instance,
            [SpeechValues.NumberedJunction] => SpeechTemplates.NumberedJunction.Instance,
            [MoreSpeechValues.CustomInstruction] => NavigationSpeechTemplates.CustomInstruction.Instance,
            [Spoken.Arrive, SpeechValues.CompanyName] => SpeechTemplates.NamedDestination.Instance,
            [MoreSpeechValues.RoundaboutPass] => NavigationSpeechTemplates.RoundaboutPass.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, Spoken.Destination] => NavigationSpeechTemplates.DestinationAtDistance.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, Spoken.BoardFerry, SpeechComma, Spoken.FerryDirection] =>
                NavigationSpeechTemplates.FerryAtDistance.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, Spoken.LaneMerge, SpeechComma, Spoken.LookAround] =>
                NavigationSpeechTemplates.LaneMergeWarningAtDistance.Instance,
            [SpeechValues.KilometerAdvance, SpeechComma, Spoken.LaneMerge, SpeechComma, Spoken.LookAround] =>
                NavigationSpeechTemplates.LaneMergeWarningAtKilometers.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, Spoken.LaneMerge, SpeechComma, MoreSpoken.ChangeEarly, _] =>
                NavigationSpeechTemplates.LaneMergeSelectionAtDistance.Instance,
            [SpeechValues.KilometerAdvance, SpeechComma, Spoken.LaneMerge, SpeechComma, MoreSpoken.ChangeEarly, _] =>
                NavigationSpeechTemplates.LaneMergeSelectionAtKilometers.Instance,
            [Spoken.LaneMerge, SpeechComma, MoreSpoken.ChangeEarly, _] => NavigationSpeechTemplates.LaneMergeSelection.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, Spoken.Toll] => SpeechTemplates.TollAtDistance.Instance,
            [SpeechValues.KilometerAdvance, SpeechComma, Spoken.Toll] => SpeechTemplates.TollAtKilometers.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, FixedSpeechText] => SpeechTemplates.ActionAtDistance.Instance,
            [SpeechValues.KilometerAdvance, SpeechComma, FixedSpeechText] => SpeechTemplates.ActionAtKilometers.Instance,
            [Spoken.CurrentRoad, SpeechComma, Spoken.ContinueDriving, SpeechValues.KilometerDistance] => SpeechTemplates.ContinueKilometers.Instance,
            [Spoken.CurrentRoad, SpeechComma, Spoken.ContinueDriving, SpeechValues.MeterDistance] => SpeechTemplates.ContinueMeters.Instance,
            [FixedSpeechText, SpeechComma, SpeechValues.ThenMeters, FixedSpeechText] => SpeechTemplates.ActionThen.Instance,
            [FixedSpeechText, SpeechComma, Spoken.ThenImmediately, FixedSpeechText] => SpeechTemplates.ActionThenImmediately.Instance,
            [FixedSpeechText, SpeechComma, Spoken.Then, FixedSpeechText] => SpeechTemplates.ActionThenAdjacent.Instance,
            [Spoken.Enter, SpeechValues.FerryFrom, SpeechComma, Spoken.TakeFerryTo, SpeechValues.FerryTo] => SpeechTemplates.FerryPassage.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, Spoken.Enter, SpeechValues.FerryFrom, SpeechComma, Spoken.TakeFerryTo, SpeechValues.FerryTo] =>
                NavigationSpeechTemplates.NamedFerryAtDistance.Instance,
            [Spoken.Arrive, SpeechValues.CompanyName, Spoken.Nearby, SpeechComma, Spoken.JourneyComplete] => SpeechTemplates.NamedDestinationNearby.Instance,
            [SpeechValues.MeterAdvance, SpeechComma, Spoken.Arrive, SpeechValues.CompanyName] => NavigationSpeechTemplates.NamedDestinationAtDistance.Instance,
            [Spoken.RoundaboutEnter, SpeechComma, MoreSpeechValues.RoundaboutLeave] => NavigationSpeechTemplates.LaneRoundabout.Instance,
            _ => Phrases.GetValueOrDefault(string.Concat(parts.Select(part => part is SpeechComma ? ',' : '*')))
        };
    }
}
