namespace LinkEts2Nav.Core.Guidance;

/// <summary>Retains the original map name so a new resource version can revise wording without moving a trigger.</summary>
internal static class PlaceNameSpeech
{
    internal static NavigationManeuver SelectDestination(NavigationManeuver maneuver, Func<PlaceSpeechValue, bool>? canSpeak)
    {
        if (maneuver.DestinationCompanyCandidate is not { } raw) return maneuver;
        bool named = canSpeak?.Invoke(new SpeechValues.CompanyName(raw)) != false;
        return maneuver with
        {
            DestinationCompanyName = named ? raw : null,
            ExecutionInstruction = named ? "到达" + raw + "货场附近，本次导航结束" : null
        };
    }

    internal static SpeechUtterance City(SpeechValues.MeterAdvance? distance, string? selected, string? raw)
    {
        var cue = (distance, selected) switch
        {
            (null, null) => SpeechTemplates.CitySoon.Instance.Create(),
            (null, not null) => SpeechTemplates.NamedCitySoon.Instance.Create(new SpeechValues.CityName(selected)),
            (not null, null) => SpeechTemplates.CityAtDistance.Instance.Create(distance),
            _ => SpeechTemplates.NamedCityAtDistance.Instance.Create(distance!, new SpeechValues.CityName(selected!))
        };
        if (raw is null) return cue;
        var names = selected is null ? null : NamedSpeechWording.Bind(cue.Text, "进入", selected, "城区，请注意减速慢行",
            "进入城区，请注意减速慢行", allowRecordedFallback: distance is null)?.Names;
        return cue with { Content = cue.Content! with { Names = names, PlaceName = new(raw, Company: false) } };
    }

    internal static SpeechUtterance Request(SpeechUtterance named, Action<SpeechUtterance>? validate)
    {
        if (named.Content?.PlaceName is null || validate is null) return named;
        try
        {
            validate(named);
            return named;
        }
        catch (Runtime.SpeechUnavailableException error) when (error.Reason == Runtime.SpeechUnavailableReason.NameUnavailable)
        {
            return Refresh(named, _ => false);
        }
    }

    internal static SpeechUtterance Refresh(SpeechUtterance cue, Func<PlaceSpeechValue, bool>? canSpeak)
    {
        if (cue.Content is not { PlaceName: { } name, Template: { } template }) return cue;
        if (template.TemplateId == SpeechTemplates.Transition.Instance.Id)
        {
            var parts = template.Resolve();
            var second = ((NestedSpeech)parts[3]).Use.Utterance();
            var arrival = Refresh(second with { Content = second.Content! with { PlaceName = name } }, canSpeak);
            return Transition(parts[0], parts[2], arrival);
        }
        if (!name.Company)
        {
            bool available = canSpeak?.Invoke(new SpeechValues.CityName(name.Raw)) != false;
            var distance = template.Resolve().OfType<SpeechValues.MeterAdvance>().SingleOrDefault();
            return City(distance, available ? name.Raw : null, name.Raw);
        }

        var destination = SelectDestination(new("destination", ManeuverKind.Destination, 0, "", "")
            { DestinationCompanyCandidate = name.Raw }, canSpeak);
        return NavigationSpeechStages.Execution(destination);
    }

    internal static SpeechUtterance Transition(SpeechPart first, SpeechPart distance, SpeechUtterance second)
    {
        var combined = SpeechTemplates.Transition.Instance.Create(first, distance, second.Content!.Template!.AsPart());
        return second.Content.PlaceName is { } place
            ? combined with { Content = combined.Content! with { PlaceName = place } }
            : combined;
    }
}
