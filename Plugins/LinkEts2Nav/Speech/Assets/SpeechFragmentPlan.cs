#if SPEECH_PACK_TOOL
namespace LinkEts2Nav.SpeechProtocol;
#else
namespace LinkEts2Nav.Core;
#endif

// The slot distinguishes the same text in different sentence positions.
public sealed record SpeechFragment(string Slot, string Text, int Start, bool Fixed)
{
    public const string KeyPrefix = "v1/";
    public string Key => KeyPrefix + Slot + "/" + Text;
}

public static class SpeechFragmentPlan
{
    public static IReadOnlyList<SpeechFragment> Resolve(SpeechUtterance utterance)
    {
        var fragments = new List<SpeechFragment>();
        int offset = 0;
        void Add(string slot, string? text, bool fixedPart = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            fragments.Add(new(slot, text, offset, fixedPart));
            offset += text.Length;
        }

        if (utterance.Content?.Journey is {} trip)
        {
            var text = new JourneySpeechText(trip.Heading, trip.DistanceNumber, trip.Kilometers, trip.Minutes);
            Add("journey-heading", trip.Heading, true);
            Add("journey-distance", text.DistanceClause);
            Add("journey-duration", utterance.Text.EndsWith('。') ? text.TimeClause : text.TimeClause[..^1]);
        }
        else if (utterance.Content?.Camera is {} camera)
        {
            const string unit = "米处，";
            string carrier = camera.Carrier;
            if (camera.DistanceNumber is {} distance && carrier.StartsWith(unit, StringComparison.Ordinal))
            {
                Add("camera-distance", distance + unit);
                carrier = carrier[unit.Length..];
            }
            Add(camera.SpeedNumber is null ? "camera-end" : "camera-middle", carrier, true);
            Add("camera-speed", camera.SpeedNumber is {} speed ? speed + (utterance.Text.EndsWith('。') ? "。" : "") : null);
        }
        else if (utterance.Content?.Names is {} names)
        {
            // Separate each grammatical role, including positions in a combined prompt.
            for (int group = 0; names is not null; group++, names = names.Following)
            {
                string role = names.Second is not null ? "ferry" :
                    names.Suffix.Contains("城区", StringComparison.Ordinal) ? "city" : "destination";
                string slot = role + "-" + (group == 0 ? "first" : "following");
                Add(slot + "-prefix", names.Prefix);
                Add(slot + "-name", names.First);
                Add(slot + "-bridge", names.Bridge);
                Add(slot + "-destination", names.Second);
                Add(slot + (names.Following is null ? "-ending" : "-middle"), names.Suffix);
            }
        }
        return fragments.Count > 1 && fragments.All(part => part.Key.Length <= 2048) &&
            string.Concat(fragments.Select(part => part.Text)) == utterance.Text ? fragments : [];
    }
}
