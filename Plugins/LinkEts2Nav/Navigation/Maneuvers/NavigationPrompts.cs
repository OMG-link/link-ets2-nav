using System.Globalization;

namespace LinkEts2Nav.Core;

public static class NavigationPrompts
{
    public const int MaximumPreviewDistanceMeters=1000;
    public const string TollApproachText = Spoken.Toll.Wording;
    public const string BorderApproachText = Spoken.BorderStation.Wording;
    public static string Action(ManeuverKind kind) => kind switch
    {
        ManeuverKind.TurnLeft => Spoken.Left.Wording, ManeuverKind.TurnRight => Spoken.Right.Wording,
        ManeuverKind.KeepLeft => Spoken.BearLeft.Wording, ManeuverKind.KeepRight => Spoken.BearRight.Wording,
        ManeuverKind.RearLeft=> Spoken.RearLeft.Wording,ManeuverKind.RearRight=> Spoken.RearRight.Wording,
        ManeuverKind.MergeLeft => Spoken.MergeLeft.Wording, ManeuverKind.MergeRight => Spoken.MergeRight.Wording,
        ManeuverKind.EnterRoundabout => Spoken.RoundaboutEnter.Wording, ManeuverKind.ExitRoundabout => Spoken.RoundaboutExit.Wording, ManeuverKind.PassRoundaboutExit => Spoken.PassExit.Wording,
        ManeuverKind.Straight => Spoken.Straight.Wording, ManeuverKind.UTurn => Spoken.UTurn.Wording,
        ManeuverKind.Merge => Spoken.Merge.Wording,
        ManeuverKind.ChooseLanes => Spoken.ChooseLanes.Wording,
        ManeuverKind.Destination => Spoken.Destination.Wording,
        ManeuverKind.BoardFerry => Spoken.BoardFerry.Wording,
        ManeuverKind.ApproachBorderStation => Spoken.BorderStation.Wording,
        ManeuverKind.ApproachTollGate => Spoken.Toll.Wording,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Number(int value) => JourneySpeechText.BelowTenThousand(value);

    public static string AtDistance(ManeuverKind kind, int meters) => AtDistance(kind,meters,0);

    public static string AtDistance(ManeuverKind kind, int meters, int ordinal, string? instruction = null)
    {
        if (meters is < 50 or > 2000 || meters % 50 != 0)
            throw new ArgumentOutOfRangeException(nameof(meters));
        return Distance(meters, round: false) + "后，" + JunctionAction(kind, instruction, ordinal);
    }

    public static string Execute(ManeuverKind kind, string? instruction = null)
        => kind switch
        {
            ManeuverKind.Destination => (instruction ?? "到达目的地附近，导航结束"),
            ManeuverKind.ApproachTollGate when instruction is null => TollApproachText,
            ManeuverKind.ApproachBorderStation when instruction is null => BorderApproachText,
            _ => (instruction ?? Action(kind))
        };

    public static string Then(string first, ManeuverKind next, double distanceMeters, string? instruction = null)
        => Then(Guidance.NavigationAudioWording.Bind(first, instructions: [first]), next, distanceMeters,
            Guidance.NavigationAudioWording.Bind(Execute(next, instruction), instructions: [instruction])).Text;

    internal static SpeechUtterance Then(SpeechUtterance first, ManeuverKind next, double distanceMeters, SpeechUtterance second)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters < 0) throw new ArgumentOutOfRangeException(nameof(distanceMeters));
        int meters = (int)(Math.Floor(distanceMeters / 10) * 10);
        SpeechPart distance = meters > 20 ? new SpeechValues.MeterDistance(Number(meters))
            : next == ManeuverKind.Destination ? EmptySpeech.Instance : Spoken.Immediately.Instance;
        return SpeechTemplates.Transition.Instance.Create(first.Content!.Template!.AsPart(), distance, second.Content!.Template!.AsPart());
    }

    public static string Immediate(ManeuverKind kind, string? instruction = null)
        => kind switch
        {
            ManeuverKind.Straight => "保持直行",
            ManeuverKind.ApproachTollGate when instruction is null => TollApproachText,
            ManeuverKind.ApproachBorderStation when instruction is null => BorderApproachText,
            _ => "即将" + (instruction ?? Action(kind))
        };

    // Zero ordinal means topology could not prove how many physical intersections lie ahead.
    public static string FirstLayer(ManeuverKind kind, double distance, int junctionOrdinal, string? instruction = null)
    {
        if (!double.IsFinite(distance) || distance < 0) throw new ArgumentOutOfRangeException(nameof(distance));
        if (distance > MaximumPreviewDistanceMeters) return Continue(distance);
        int meters = (int)RoundDistance(distance);
        if (!CanUseJunctionOrdinal(kind)) junctionOrdinal = 0;
        if (meters < 50 && junctionOrdinal <= 1) return Immediate(kind,instruction);
        return (meters >= 50 ? Distance(meters,round:false) + "后，" : "") + JunctionAction(kind, instruction, junctionOrdinal);
    }

    public static string Continue(double distance) => ContinueUtterance(distance).Text;

    internal static SpeechUtterance ContinueUtterance(double distance)
    {
        string formatted = Distance(distance);
        return formatted.EndsWith("公里", StringComparison.Ordinal)
            ? SpeechTemplates.ContinueKilometers.Instance.Create(new SpeechValues.KilometerDistance(formatted[..^2]))
            : SpeechTemplates.ContinueMeters.Instance.Create(new SpeechValues.MeterDistance(formatted[..^1]));
    }

    public static string Continue() => SpeechTemplates.ContinueUntilPrompt.Instance.Example;

    private static string JunctionAction(ManeuverKind kind, string? instruction, int ordinal)
    {
        string action = instruction ?? Action(kind);
        if (ordinal <= 1 || !CanUseJunctionOrdinal(kind)) return action;
        if (action.StartsWith("分岔口", StringComparison.Ordinal)) action = action[3..].TrimStart('，');
        return "在第" + Number(ordinal) + "个路口" + action;
    }

    internal static bool CanUseJunctionOrdinal(ManeuverKind kind) => kind is ManeuverKind.TurnLeft or ManeuverKind.TurnRight
        or ManeuverKind.UTurn or ManeuverKind.RearLeft or ManeuverKind.RearRight
        or ManeuverKind.KeepLeft or ManeuverKind.KeepRight or ManeuverKind.ChooseLanes;

    public static int DistanceStep(double distance) => distance > 10000 ? 1000 : distance > 1000 ? 100 : 50;

    public static double RoundDistance(double distance)
    {
        if (!double.IsFinite(distance) || distance < 0) throw new ArgumentOutOfRangeException(nameof(distance));
        int step = DistanceStep(distance);
        return Math.Floor(distance / step) * step;
    }

    private static string MeterNumber(int value) => Number(value).Replace("二百", "两百", StringComparison.Ordinal);

    internal static string Distance(double distance, bool round = true)
    {
        if (!double.IsFinite(distance) || distance < 50) throw new ArgumentOutOfRangeException(nameof(distance));
        double meters = round ? RoundDistance(distance) : distance;
        if (meters < 1000) return MeterNumber((int)meters) + "米";
        double kilometers = meters / 1000;
        int whole = (int)Math.Min(int.MaxValue, Math.Floor(kilometers));
        string number = whole <= 9999 ? Number(whole) : whole.ToString(CultureInfo.InvariantCulture);
        int hundredths = (int)Math.Round((kilometers - Math.Floor(kilometers)) * 100);
        if (hundredths != 0)
        {
            string fraction = hundredths.ToString("00", CultureInfo.InvariantCulture).TrimEnd('0');
            number += "点" + string.Concat(fraction.Select(c => JourneySpeechText.Digits[c-'0']));
        }
        if (hundredths == 0) number = whole == 2 ? "两" : number.Replace("二百", "两百", StringComparison.Ordinal);
        return number + "公里";
    }

    public static string Advance(ManeuverKind kind) => AtDistance(kind,500);
    public static string Near(ManeuverKind kind) => AtDistance(kind,50);
    public static string Generic(ManeuverKind kind) => Immediate(kind);
    public static IEnumerable<string> AllTexts()
    {
        yield return TollApproachText;
        yield return BorderApproachText;
        for (int distance = 50; distance <= MaximumPreviewDistanceMeters; distance += 50)
        {
            yield return AtDistance(ManeuverKind.ApproachTollGate, distance);
            yield return AtDistance(ManeuverKind.ApproachBorderStation, distance);
        }
        foreach (var kind in Enum.GetValues<ManeuverKind>())
        {
            // Lane selection carries its actual lane set in Instruction and is
            // synthesized through the normal dynamic-text cache.
            if(kind is ManeuverKind.ChooseLanes or ManeuverKind.ApproachTollGate or ManeuverKind.ApproachBorderStation)continue;
            foreach (int distance in new[] { 2000,1000,500,450,400,350,300,250,200,150,100,50 })
                yield return AtDistance(kind,distance);
            yield return Immediate(kind);
            yield return Execute(kind);
        }
    }
}

