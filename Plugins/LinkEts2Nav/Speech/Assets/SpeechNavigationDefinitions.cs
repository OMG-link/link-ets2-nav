#if SPEECH_PACK_TOOL
namespace LinkEts2Nav.SpeechProtocol;
#else
namespace LinkEts2Nav.Core;
#endif

internal static class MoreSpoken
{
    internal sealed class SingleLaneLeft : FixedSpeechText
    {
        internal static SingleLaneLeft Instance { get; } = new();
        private SingleLaneLeft() : base("走左侧车道") { }
    }

    internal sealed class SingleLaneRight : FixedSpeechText
    {
        internal static SingleLaneRight Instance { get; } = new();
        private SingleLaneRight() : base("走右侧车道") { }
    }

    internal sealed class OuterLaneLeft : FixedSpeechText
    {
        internal static OuterLaneLeft Instance { get; } = new();
        private OuterLaneLeft() : base("走最左侧车道") { }
    }

    internal sealed class OuterLaneRight : FixedSpeechText
    {
        internal static OuterLaneRight Instance { get; } = new();
        private OuterLaneRight() : base("走最右侧车道") { }
    }

    internal sealed class MiddleLane : FixedSpeechText
    {
        internal static MiddleLane Instance { get; } = new();
        private MiddleLane() : base("走中间车道") { }
    }

    internal sealed class Fork : FixedSpeechText
    {
        internal static Fork Instance { get; } = new();
        private Fork() : base("分岔口") { }
    }

    internal sealed class ForkLeft : FixedSpeechText
    {
        internal static ForkLeft Instance { get; } = new();
        private ForkLeft() : base("分岔口靠左") { }
    }

    internal sealed class ForkRight : FixedSpeechText
    {
        internal static ForkRight Instance { get; } = new();
        private ForkRight() : base("分岔口靠右") { }
    }

    internal sealed class KeepToLeft : FixedSpeechText
    {
        internal static KeepToLeft Instance { get; } = new();
        private KeepToLeft() : base("靠左") { }
    }

    internal sealed class KeepToRight : FixedSpeechText
    {
        internal static KeepToRight Instance { get; } = new();
        private KeepToRight() : base("靠右") { }
    }

    internal sealed class CloseExits : FixedSpeechText
    {
        internal static CloseExits Instance { get; } = new();
        private CloseExits() : base("有多个相近出口") { }
    }

    internal sealed class Please : FixedSpeechText
    {
        internal static Please Instance { get; } = new();
        private Please() : base("请") { }
    }

    internal sealed class ChangeEarly : FixedSpeechText
    {
        internal static ChangeEarly Instance { get; } = new();
        private ChangeEarly() : base("建议提前") { }
    }
}

internal static class MoreSpeechValues
{
    internal sealed class CustomInstruction(string value) : VariableSpeech("", value, "")
    {
        internal override VariableSpeech WithValue(string value) => new CustomInstruction(value);
    }

    internal sealed class LaneCountLeft(string value) : VariableSpeech("走左侧", value, "车道")
    {
        internal override VariableSpeech WithValue(string value) => new LaneCountLeft(value);
    }

    internal sealed class LaneCountRight(string value) : VariableSpeech("走右侧", value, "车道")
    {
        internal override VariableSpeech WithValue(string value) => new LaneCountRight(value);
    }

    internal sealed class LaneCountMiddle(string value) : VariableSpeech("走中间", value, "条车道")
    {
        internal override VariableSpeech WithValue(string value) => new LaneCountMiddle(value);
    }

    internal sealed class RoundaboutLeave(string value) : VariableSpeech("请从第", value, "出口驶出")
    {
        internal override VariableSpeech WithValue(string value) => new RoundaboutLeave(value);
    }

    internal sealed class RoundaboutPass(string value) : VariableSpeech("经过第", value, "出口")
    {
        internal override VariableSpeech WithValue(string value) => new RoundaboutPass(value);
    }

    internal sealed class JunctionOrdinal(string value) : VariableSpeech("在第", value, "个路口")
    {
        internal override VariableSpeech WithValue(string value) => new JunctionOrdinal(value);
    }
}

internal static class NavigationSpeechTemplates
{
    internal sealed class NamedFerryAtDistance : SpeechTemplate
    {
        internal static NamedFerryAtDistance Instance { get; } = new();
        private NamedFerryAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.Enter.Instance, new SpeechValues.FerryFrom("多佛"),
                SpeechComma.Instance, Spoken.TakeFerryTo.Instance, new SpeechValues.FerryTo("加来")],
            [true, false, false, true, false, false, true]) { }
    }

    internal sealed class FerryAtDistance : SpeechTemplate
    {
        internal static FerryAtDistance Instance { get; } = new();
        private FerryAtDistance() : base([new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.BoardFerry.Instance, SpeechComma.Instance, Spoken.FerryDirection.Instance], [true, false, false, false, false]) { }
    }

    internal sealed class NamedDestinationAtDistance : SpeechTemplate
    {
        internal static NamedDestinationAtDistance Instance { get; } = new();
        private NamedDestinationAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.Arrive.Instance, new SpeechValues.CompanyName("IKEA")],
            [true, false, false, true]) { }
    }

    internal sealed class DestinationAtDistance : SpeechTemplate
    {
        internal static DestinationAtDistance Instance { get; } = new();
        private DestinationAtDistance() : base([new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.Destination.Instance], [true, false, false]) { }
    }

    internal sealed class LaneRoundabout : SpeechTemplate
    {
        internal static LaneRoundabout Instance { get; } = new();
        private LaneRoundabout() : base([Spoken.RoundaboutEnter.Instance, SpeechComma.Instance, new MoreSpeechValues.RoundaboutLeave("二")], [false, false, true]) { }
    }
    internal sealed class CustomInstruction : SpeechTemplate
    {
        internal static CustomInstruction Instance { get; } = new();
        private CustomInstruction() : base([new MoreSpeechValues.CustomInstruction("注意前方道路变窄")], [true]) { }
    }

    internal sealed class LaneCountLeft : SpeechTemplate
    {
        internal static LaneCountLeft Instance { get; } = new();
        private LaneCountLeft() : base([new MoreSpeechValues.LaneCountLeft("两")], [true]) { }
    }

    internal sealed class LaneCountRight : SpeechTemplate
    {
        internal static LaneCountRight Instance { get; } = new();
        private LaneCountRight() : base([new MoreSpeechValues.LaneCountRight("两")], [true]) { }
    }

    internal sealed class LaneCountMiddle : SpeechTemplate
    {
        internal static LaneCountMiddle Instance { get; } = new();
        private LaneCountMiddle() : base([new MoreSpeechValues.LaneCountMiddle("两")], [true]) { }
    }

    internal sealed class RoundaboutLeave : SpeechTemplate
    {
        internal static RoundaboutLeave Instance { get; } = new();
        private RoundaboutLeave() : base([new MoreSpeechValues.RoundaboutLeave("三")], [true]) { }
    }

    internal sealed class RoundaboutPass : SpeechTemplate
    {
        internal static RoundaboutPass Instance { get; } = new();
        private RoundaboutPass() : base([new MoreSpeechValues.RoundaboutPass("三")], [true]) { }
    }

    internal sealed class JunctionOrdinal : SpeechTemplate
    {
        internal static JunctionOrdinal Instance { get; } = new();
        private JunctionOrdinal() : base([new MoreSpeechValues.JunctionOrdinal("三")], [true]) { }
    }
    internal sealed class LaneMergeWarning : SpeechTemplate
    {
        internal static LaneMergeWarning Instance { get; } = new();
        private LaneMergeWarning() : base(
            [Spoken.LaneMerge.Instance, SpeechComma.Instance, Spoken.LookAround.Instance],
            [false, false, false]) { }
    }

    internal sealed class LaneMergeWarningAtDistance : SpeechTemplate
    {
        internal static LaneMergeWarningAtDistance Instance { get; } = new();
        private LaneMergeWarningAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.LaneMerge.Instance, SpeechComma.Instance, Spoken.LookAround.Instance],
            [true, false, false, false, false]) { }
    }

    internal sealed class LaneMergeWarningAtKilometers : SpeechTemplate
    {
        internal static LaneMergeWarningAtKilometers Instance { get; } = new();
        private LaneMergeWarningAtKilometers() : base(
            [new SpeechValues.KilometerAdvance("一"), SpeechComma.Instance, Spoken.LaneMerge.Instance, SpeechComma.Instance, Spoken.LookAround.Instance],
            [true, false, false, false, false]) { }
    }

    internal sealed class LaneMergeSelection : SpeechTemplate
    {
        internal static LaneMergeSelection Instance { get; } = new();
        private LaneMergeSelection() : base(
            [Spoken.LaneMerge.Instance, SpeechComma.Instance, MoreSpoken.ChangeEarly.Instance, MoreSpoken.SingleLaneLeft.Instance],
            [false, false, false, true]) { }
        internal override bool AllowsAlternativePart(int index) => index == 3;
    }

    internal sealed class LaneMergeSelectionAtDistance : SpeechTemplate
    {
        internal static LaneMergeSelectionAtDistance Instance { get; } = new();
        private LaneMergeSelectionAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.LaneMerge.Instance, SpeechComma.Instance, MoreSpoken.ChangeEarly.Instance, MoreSpoken.SingleLaneLeft.Instance],
            [true, false, false, false, false, true]) { }
        internal override bool AllowsAlternativePart(int index) => index == 5;
    }

    internal sealed class LaneMergeSelectionAtKilometers : SpeechTemplate
    {
        internal static LaneMergeSelectionAtKilometers Instance { get; } = new();
        private LaneMergeSelectionAtKilometers() : base(
            [new SpeechValues.KilometerAdvance("一"), SpeechComma.Instance, Spoken.LaneMerge.Instance, SpeechComma.Instance, MoreSpoken.ChangeEarly.Instance, MoreSpoken.SingleLaneLeft.Instance],
            [true, false, false, false, false, true]) { }
        internal override bool AllowsAlternativePart(int index) => index == 5;
    }

    internal sealed class Clause : NavigationPhraseTemplate
    {
        internal static Clause Instance { get; } = new();
        private Clause() : base(
            [new MoreSpeechValues.RoundaboutPass("二")]) { }
    }

    internal sealed class TwoClauses : NavigationPhraseTemplate
    {
        internal static TwoClauses Instance { get; } = new();
        private TwoClauses() : base(
            [MoreSpoken.ForkRight.Instance, SpeechComma.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }

    internal sealed class ThreeClauses : NavigationPhraseTemplate
    {
        internal static ThreeClauses Instance { get; } = new();
        private ThreeClauses() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, MoreSpoken.ForkRight.Instance, SpeechComma.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }

    internal sealed class FourClauses : NavigationPhraseTemplate
    {
        internal static FourClauses Instance { get; } = new();
        private FourClauses() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, MoreSpoken.CloseExits.Instance, SpeechComma.Instance, Spoken.BearRight.Instance, SpeechComma.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }

    internal sealed class PrefixedClause : NavigationPhraseTemplate
    {
        internal static PrefixedClause Instance { get; } = new();
        private PrefixedClause() : base(
            [new MoreSpeechValues.JunctionOrdinal("三"), Spoken.Left.Instance]) { }
    }

    internal sealed class PrefixedClauseAndLane : NavigationPhraseTemplate
    {
        internal static PrefixedClauseAndLane Instance { get; } = new();
        private PrefixedClauseAndLane() : base(
            [new MoreSpeechValues.JunctionOrdinal("三"), Spoken.Left.Instance, SpeechComma.Instance, MoreSpoken.SingleLaneLeft.Instance]) { }
    }

    internal sealed class DistanceAndPrefixedClause : NavigationPhraseTemplate
    {
        internal static DistanceAndPrefixedClause Instance { get; } = new();
        private DistanceAndPrefixedClause() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, new MoreSpeechValues.JunctionOrdinal("三"), Spoken.Left.Instance]) { }
    }

    internal sealed class DistanceAndPrefixedClauseAndLane : NavigationPhraseTemplate
    {
        internal static DistanceAndPrefixedClauseAndLane Instance { get; } = new();
        private DistanceAndPrefixedClauseAndLane() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, new MoreSpeechValues.JunctionOrdinal("三"), Spoken.Left.Instance, SpeechComma.Instance, MoreSpoken.SingleLaneLeft.Instance]) { }
    }

    internal sealed class DistanceThenForkAndLane : NavigationPhraseTemplate
    {
        internal static DistanceThenForkAndLane Instance { get; } = new();
        private DistanceThenForkAndLane() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, MoreSpoken.ForkRight.Instance, SpeechComma.Instance, MoreSpoken.Please.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }

    internal sealed class TwoActionsAndLane : NavigationPhraseTemplate
    {
        internal static TwoActionsAndLane Instance { get; } = new();
        private TwoActionsAndLane() : base(
            [Spoken.BearRight.Instance, SpeechComma.Instance, Spoken.TrafficLeft.Instance, SpeechComma.Instance, new SpeechValues.ThenMeters("四十"), Spoken.Left.Instance, SpeechComma.Instance, MoreSpoken.SingleLaneLeft.Instance]) { }
    }

    internal sealed class TwoPrefixedActions : NavigationPhraseTemplate
    {
        internal static TwoPrefixedActions Instance { get; } = new();
        private TwoPrefixedActions() : base(
            [MoreSpoken.Please.Instance, MoreSpoken.SingleLaneLeft.Instance, SpeechComma.Instance, new SpeechValues.ThenMeters("五十"), Spoken.Right.Instance]) { }
    }

    internal sealed class ActionThenPrefixedLane : NavigationPhraseTemplate
    {
        internal static ActionThenPrefixedLane Instance { get; } = new();
        private ActionThenPrefixedLane() : base(
            [Spoken.Left.Instance, SpeechComma.Instance, new SpeechValues.ThenMeters("五十"), MoreSpoken.Please.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }

    internal sealed class PrefixedActionThenPrefixedLane : NavigationPhraseTemplate
    {
        internal static PrefixedActionThenPrefixedLane Instance { get; } = new();
        private PrefixedActionThenPrefixedLane() : base(
            [MoreSpoken.Please.Instance, MoreSpoken.SingleLaneLeft.Instance, SpeechComma.Instance, new SpeechValues.ThenMeters("五十"), MoreSpoken.Please.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }

    internal sealed class ActionThenTurnWithLane : NavigationPhraseTemplate
    {
        internal static ActionThenTurnWithLane Instance { get; } = new();
        private ActionThenTurnWithLane() : base(
            [Spoken.Left.Instance, SpeechComma.Instance, new SpeechValues.ThenMeters("五十"), Spoken.Right.Instance,
                SpeechComma.Instance, MoreSpoken.Please.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }

    internal sealed class ActionThenPrefixedForkAndLane : NavigationPhraseTemplate
    {
        internal static ActionThenPrefixedForkAndLane Instance { get; } = new();
        private ActionThenPrefixedForkAndLane() : base(
            [Spoken.Left.Instance, SpeechComma.Instance, new SpeechValues.ThenMeters("五十"), MoreSpoken.Please.Instance, Spoken.BearRight.Instance, SpeechComma.Instance, MoreSpoken.SingleLaneRight.Instance]) { }
    }


}

internal abstract class NavigationPhraseTemplate(SpeechPart[] parts) : SpeechTemplate(
    parts, parts.Select(part => part is not SpeechComma).ToArray())
{
    internal string Pattern { get; } = string.Concat(parts.Select(part => part is SpeechComma ? ',' : '*'));
    internal override bool AllowsAlternativePart(int index) => true;
}
