#if SPEECH_PACK_TOOL
namespace LinkEts2Nav.SpeechProtocol;
#else
namespace LinkEts2Nav.Core;
#endif

internal static class Spoken
{
    internal sealed class Left : FixedSpeechText
    {
        internal const string Wording = "左转";
        internal static Left Instance { get; } = new();
        private Left() : base(Wording) { }
    }

    internal sealed class Right : FixedSpeechText
    {
        internal const string Wording = "右转";
        internal static Right Instance { get; } = new();
        private Right() : base(Wording) { }
    }

    internal sealed class BearLeft : FixedSpeechText
    {
        internal const string Wording = "向左前方行驶";
        internal static BearLeft Instance { get; } = new();
        private BearLeft() : base(Wording) { }
    }

    internal sealed class BearRight : FixedSpeechText
    {
        internal const string Wording = "向右前方行驶";
        internal static BearRight Instance { get; } = new();
        private BearRight() : base(Wording) { }
    }

    internal sealed class RearLeft : FixedSpeechText
    {
        internal const string Wording = "向左后方行驶";
        internal static RearLeft Instance { get; } = new();
        private RearLeft() : base(Wording) { }
    }

    internal sealed class RearRight : FixedSpeechText
    {
        internal const string Wording = "向右后方行驶";
        internal static RearRight Instance { get; } = new();
        private RearRight() : base(Wording) { }
    }

    internal sealed class MergeLeft : FixedSpeechText
    {
        internal const string Wording = "向左前方进入主路";
        internal static MergeLeft Instance { get; } = new();
        private MergeLeft() : base(Wording) { }
    }

    internal sealed class MergeRight : FixedSpeechText
    {
        internal const string Wording = "向右前方进入主路";
        internal static MergeRight Instance { get; } = new();
        private MergeRight() : base(Wording) { }
    }

    internal sealed class RoundaboutEnter : FixedSpeechText
    {
        internal const string Wording = "进入环岛";
        internal static RoundaboutEnter Instance { get; } = new();
        private RoundaboutEnter() : base(Wording) { }
    }

    internal sealed class RoundaboutExit : FixedSpeechText
    {
        internal const string Wording = "驶出环岛";
        internal static RoundaboutExit Instance { get; } = new();
        private RoundaboutExit() : base(Wording) { }
    }

    internal sealed class PassExit : FixedSpeechText
    {
        internal const string Wording = "经过出口";
        internal static PassExit Instance { get; } = new();
        private PassExit() : base(Wording) { }
    }

    internal sealed class Straight : FixedSpeechText
    {
        internal const string Wording = "直行";
        internal static Straight Instance { get; } = new();
        private Straight() : base(Wording) { }
    }

    internal sealed class UTurn : FixedSpeechText
    {
        internal const string Wording = "掉头";
        internal static UTurn Instance { get; } = new();
        private UTurn() : base(Wording) { }
    }

    internal sealed class Merge : FixedSpeechText
    {
        internal const string Wording = "汇入主路";
        internal static Merge Instance { get; } = new();
        private Merge() : base(Wording) { }
    }

    internal sealed class ChooseLanes : FixedSpeechText
    {
        internal const string Wording = "按指定车道行驶";
        internal static ChooseLanes Instance { get; } = new();
        private ChooseLanes() : base(Wording) { }
    }

    internal sealed class Destination : FixedSpeechText
    {
        internal const string Wording = "到达目的地";
        internal static Destination Instance { get; } = new();
        private Destination() : base(Wording) { }
    }

    internal sealed class BoardFerry : FixedSpeechText
    {
        internal const string Wording = "进入码头";
        internal static BoardFerry Instance { get; } = new();
        private BoardFerry() : base(Wording) { }
    }

    internal sealed class Toll : FixedSpeechText
    {
        internal const string Wording = "到达收费站";
        internal static Toll Instance { get; } = new();
        private Toll() : base(Wording) { }
    }

    internal sealed class BorderStation : FixedSpeechText
    {
        internal const string Wording = "到达边检站";
        internal static BorderStation Instance { get; } = new();
        private BorderStation() : base(Wording) { }
    }

    internal sealed class DestinationNearby : FixedSpeechText
    {
        internal const string Wording = "到达目的地附近";
        internal static DestinationNearby Instance { get; } = new();
        private DestinationNearby() : base(Wording) { }
    }

    internal sealed class NavigationComplete : FixedSpeechText
    {
        internal const string Wording = "导航结束";
        internal static NavigationComplete Instance { get; } = new();
        private NavigationComplete() : base(Wording) { }
    }

    internal sealed class CurrentRoad : FixedSpeechText
    {
        internal const string Wording = "沿当前道路";
        internal static CurrentRoad Instance { get; } = new();
        private CurrentRoad() : base(Wording) { }
    }

    internal sealed class ContinueDriving : FixedSpeechText
    {
        internal const string Wording = "继续行驶";
        internal static ContinueDriving Instance { get; } = new();
        private ContinueDriving() : base(Wording) { }
    }

    internal sealed class ContinueUntilPrompt : FixedSpeechText
    {
        internal const string Wording = "在听到下一条语音提示前";
        internal static ContinueUntilPrompt Instance { get; } = new();
        private ContinueUntilPrompt() : base(Wording) { }
    }

    internal sealed class DriveCurrentRoad : FixedSpeechText
    {
        internal const string Wording = "请沿当前道路行驶";
        internal static DriveCurrentRoad Instance { get; } = new();
        private DriveCurrentRoad() : base(Wording) { }
    }

    internal sealed class GreenLight : FixedSpeechText
    {
        internal const string Wording = "红灯即将变绿";
        internal static GreenLight Instance { get; } = new();
        private GreenLight() : base(Wording) { }
    }

    internal sealed class WeakSignal : FixedSpeechText
    {
        internal const string Wording = "卫星定位信号弱";
        internal static WeakSignal Instance { get; } = new();
        private WeakSignal() : base(Wording) { }
    }

    internal sealed class PositionUpdatesDelayed : FixedSpeechText
    {
        internal const string Wording = "位置更新可能不及时";
        internal static PositionUpdatesDelayed Instance { get; } = new();
        private PositionUpdatesDelayed() : base(Wording) { }
    }

    internal sealed class Camera : FixedSpeechText
    {
        internal const string Wording = "有测速照相";
        internal static Camera Instance { get; } = new();
        private Camera() : base(Wording) { }
    }

    internal sealed class CameraAhead : FixedSpeechText
    {
        internal const string Wording = "前方有测速照相";
        internal static CameraAhead Instance { get; } = new();
        private CameraAhead() : base(Wording) { }
    }

    internal sealed class CameraUncalibrated : FixedSpeechText
    {
        internal const string Wording = "正靠近未校准的探头";
        internal static CameraUncalibrated Instance { get; } = new();
        private CameraUncalibrated() : base(Wording) { }
    }

    internal sealed class CameraDirectionUnknown : FixedSpeechText
    {
        internal const string Wording = "无法获取其监测方向";
        internal static CameraDirectionUnknown Instance { get; } = new();
        private CameraDirectionUnknown() : base(Wording) { }
    }

    internal sealed class SlowDown : FixedSpeechText
    {
        internal const string Wording = "请减速慢行";
        internal static SlowDown Instance { get; } = new();
        private SlowDown() : base(Wording) { }
    }

    internal sealed class Enter : FixedSpeechText
    {
        internal static Enter Instance { get; } = new();
        private Enter() : base("进入") { }
    }

    internal sealed class EnterSoon : FixedSpeechText
    {
        internal static EnterSoon Instance { get; } = new();
        private EnterSoon() : base("即将进入") { }
    }

    internal sealed class Arrive : FixedSpeechText
    {
        internal static Arrive Instance { get; } = new();
        private Arrive() : base("到达") { }
    }

    internal sealed class Nearby : FixedSpeechText
    {
        internal static Nearby Instance { get; } = new();
        private Nearby() : base("附近") { }
    }

    internal sealed class TakeFerryTo : FixedSpeechText
    {
        internal static TakeFerryTo Instance { get; } = new();
        private TakeFerryTo() : base("乘坐前往") { }
    }

    internal sealed class CityGeneric : FixedSpeechText
    {
        internal const string Wording = "进入城区";
        internal static CityGeneric Instance { get; } = new();
        private CityGeneric() : base(Wording) { }
    }

    internal sealed class CitySoon : FixedSpeechText
    {
        internal const string Wording = "即将进入城区";
        internal static CitySoon Instance { get; } = new();
        private CitySoon() : base(Wording) { }
    }

    internal sealed class CitySlowDown : FixedSpeechText
    {
        internal const string Wording = "请注意减速慢行";
        internal static CitySlowDown Instance { get; } = new();
        private CitySlowDown() : base(Wording) { }
    }

    internal sealed class NarrowRoad : FixedSpeechText
    {
        internal const string Wording = "进入窄路";
        internal static NarrowRoad Instance { get; } = new();
        private NarrowRoad() : base(Wording) { }
    }

    internal sealed class NarrowRoadSoon : FixedSpeechText
    {
        internal const string Wording = "即将进入窄路";
        internal static NarrowRoadSoon Instance { get; } = new();
        private NarrowRoadSoon() : base(Wording) { }
    }

    internal sealed class NarrowRoadCaution : FixedSpeechText
    {
        internal const string Wording = "请减速观察";
        internal static NarrowRoadCaution Instance { get; } = new();
        private NarrowRoadCaution() : base(Wording) { }
    }

    internal sealed class StartJourney : FixedSpeechText
    {
        internal const string Wording = "准备出发";
        internal static StartJourney Instance { get; } = new();
        private StartJourney() : base(Wording) { }
    }

    internal sealed class ReplanJourney : FixedSpeechText
    {
        internal const string Wording = "重新规划路线";
        internal static ReplanJourney Instance { get; } = new();
        private ReplanJourney() : base(Wording) { }
    }

    internal sealed class FerryDirection : FixedSpeechText
    {
        internal const string Wording = "按导航方向乘坐轮渡";
        internal static FerryDirection Instance { get; } = new();
        private FerryDirection() : base(Wording) { }
    }

    internal sealed class JourneyComplete : FixedSpeechText
    {
        internal const string Wording = "本次导航结束";
        internal static JourneyComplete Instance { get; } = new();
        private JourneyComplete() : base(Wording) { }
    }

    internal sealed class CurrentJunction : FixedSpeechText
    {
        internal const string Wording = "直行通过当前路口";
        internal static CurrentJunction Instance { get; } = new();
        private CurrentJunction() : base(Wording) { }
    }

    internal sealed class MultipleJunctions : FixedSpeechText
    {
        internal const string Wording = "注意在前方多个路口保持直行";
        internal static MultipleJunctions Instance { get; } = new();
        private MultipleJunctions() : base(Wording) { }
    }

    internal sealed class KeepStraight : FixedSpeechText
    {
        internal const string Wording = "保持直行";
        internal static KeepStraight Instance { get; } = new();
        private KeepStraight() : base(Wording) { }
    }

    internal sealed class TrafficLeft : FixedSpeechText
    {
        internal const string Wording = "注意左侧来车";
        internal static TrafficLeft Instance { get; } = new();
        private TrafficLeft() : base(Wording) { }
    }

    internal sealed class TrafficRight : FixedSpeechText
    {
        internal const string Wording = "注意右侧来车";
        internal static TrafficRight Instance { get; } = new();
        private TrafficRight() : base(Wording) { }
    }

    internal sealed class LaneMerge : FixedSpeechText
    {
        internal const string Wording = "车道合并";
        internal static LaneMerge Instance { get; } = new();
        private LaneMerge() : base(Wording) { }
    }

    internal sealed class LookAround : FixedSpeechText
    {
        internal const string Wording = "请注意观察";
        internal static LookAround Instance { get; } = new();
        private LookAround() : base(Wording) { }
    }

    internal sealed class ThenSeparator : FixedSpeechText
    {
        internal static ThenSeparator Instance { get; } = new();
        private ThenSeparator() : base("，然后", leadingPause: true) { }
    }

    internal sealed class Immediately : FixedSpeechText
    {
        internal static Immediately Instance { get; } = new();
        private Immediately() : base("立即") { }
    }

    internal sealed class Then : FixedSpeechText
    {
        internal const string Wording = "然后";
        internal static Then Instance { get; } = new();
        private Then() : base(Wording) { }
    }

    internal sealed class ThenImmediately : FixedSpeechText
    {
        internal const string Wording = "然后立即";
        internal static ThenImmediately Instance { get; } = new();
        private ThenImmediately() : base(Wording) { }
    }
}

internal static class SpeechValues
{
    internal sealed class MeterAdvance(string value) : VariableSpeech("", value, "米后")
    {
        internal override VariableSpeech WithValue(string value) => new MeterAdvance(value);
    }

    internal sealed class KilometerAdvance(string value) : VariableSpeech("", value, "公里后")
    {
        internal override VariableSpeech WithValue(string value) => new KilometerAdvance(value);
    }

    internal sealed class KilometerDistance(string value) : VariableSpeech("", value, "公里")
    {
        internal override VariableSpeech WithValue(string value) => new KilometerDistance(value);
    }

    internal sealed class MeterDistance(string value) : VariableSpeech("", value, "米")
    {
        internal override VariableSpeech WithValue(string value) => new MeterDistance(value);
    }

    internal sealed class LaneFromRight(string value) : VariableSpeech("走右侧", value, "车道")
    {
        internal override VariableSpeech WithValue(string value) => new LaneFromRight(value);
    }

    internal sealed class LaneFromLeft(string value) : VariableSpeech("走左侧", value, "车道")
    {
        internal override VariableSpeech WithValue(string value) => new LaneFromLeft(value);
    }

    internal sealed class CityName(string value) : PlaceSpeechValue("", value, "城区")
    {
        internal override VariableSpeech WithValue(string value) => new CityName(value);
    }

    internal sealed class CompanyName(string value) : PlaceSpeechValue("", value, "货场")
    {
        internal override VariableSpeech WithValue(string value) => new CompanyName(value);
    }

    internal sealed class FerryFrom(string value) : PlaceSpeechValue("", value, "码头")
    {
        internal override VariableSpeech WithValue(string value) => new FerryFrom(value);
    }

    internal sealed class FerryTo(string value) : PlaceSpeechValue("", value, "的轮渡")
    {
        internal override VariableSpeech WithValue(string value) => new FerryTo(value);
    }

    internal sealed class JourneyMeters(string value) : VariableSpeech("全程", value, "米")
    {
        internal override VariableSpeech WithValue(string value) => new JourneyMeters(value);
    }

    internal sealed class JourneyKilometers(string value) : VariableSpeech("全程", value, "公里")
    {
        internal override VariableSpeech WithValue(string value) => new JourneyKilometers(value);
    }

    internal sealed class JourneyDuration(string value) : VariableSpeech("大约需要", value, "分钟")
    {
        internal override VariableSpeech WithValue(string value) => new JourneyDuration(value);
    }

    internal sealed class CameraDistance(string value) : VariableSpeech("", value, "米处")
    {
        internal override VariableSpeech WithValue(string value) => new CameraDistance(value);
    }

    internal sealed class CameraLimit(string value) : VariableSpeech("限速", value, "")
    {
        internal override VariableSpeech WithValue(string value) => new CameraLimit(value);
    }

    internal sealed class NumberedJunction(string value) : VariableSpeech("直行通过第", value, "个路口")
    {
        internal override VariableSpeech WithValue(string value) => new NumberedJunction(value);
    }

    internal sealed class ThenMeters(string value) : VariableSpeech("然后", value, "米")
    {
        internal override VariableSpeech WithValue(string value) => new ThenMeters(value);
    }
}

internal static class SpeechTemplates
{
    internal sealed class Arrived : SpeechTemplate
    {
        internal static Arrived Instance { get; } = new();
        private Arrived() : base(
            [Spoken.Destination.Instance],
            [false]) { }
    }

    internal sealed class GreenLight : SpeechTemplate
    {
        internal static GreenLight Instance { get; } = new();
        private GreenLight() : base(
            [Spoken.GreenLight.Instance],
            [false]) { }
    }

    internal sealed class WeakSignal : SpeechTemplate
    {
        internal static WeakSignal Instance { get; } = new();
        private WeakSignal() : base(
            [Spoken.WeakSignal.Instance, SpeechComma.Instance, Spoken.PositionUpdatesDelayed.Instance],
            [false, false, false]) { }
    }

    internal sealed class CurrentJunction : SpeechTemplate
    {
        internal static CurrentJunction Instance { get; } = new();
        private CurrentJunction() : base(
            [Spoken.CurrentJunction.Instance],
            [false]) { }
    }

    internal sealed class MultipleJunctions : SpeechTemplate
    {
        internal static MultipleJunctions Instance { get; } = new();
        private MultipleJunctions() : base(
            [Spoken.MultipleJunctions.Instance],
            [false]) { }
    }

    internal sealed class KeepStraight : SpeechTemplate
    {
        internal static KeepStraight Instance { get; } = new();
        private KeepStraight() : base(
            [Spoken.KeepStraight.Instance],
            [false]) { }
    }

    internal sealed class CameraClose : SpeechTemplate
    {
        internal static CameraClose Instance { get; } = new();
        private CameraClose() : base(
            [Spoken.Camera.Instance],
            [false]) { }
    }

    internal sealed class CameraAhead : SpeechTemplate
    {
        internal static CameraAhead Instance { get; } = new();
        private CameraAhead() : base(
            [Spoken.CameraAhead.Instance],
            [false]) { }
    }

    internal sealed class Action : SpeechTemplate
    {
        internal static Action Instance { get; } = new();
        private Action() : base(
            [Spoken.Left.Instance],
            [true]) { }
    }

    internal sealed class ActionAtDistance : SpeechTemplate
    {
        internal static ActionAtDistance Instance { get; } = new();
        private ActionAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.Left.Instance],
            [true, false, true]) { }
    }

    internal sealed class ActionAtKilometers : SpeechTemplate
    {
        internal static ActionAtKilometers Instance { get; } = new();
        private ActionAtKilometers() : base(
            [new SpeechValues.KilometerAdvance("一"), SpeechComma.Instance, Spoken.Left.Instance],
            [true, false, true]) { }
    }

    internal sealed class Transition : SpeechTemplate
    {
        internal static Transition Instance { get; } = new();
        private Transition() : base(
            [Action.Instance.CreateUse(Spoken.Left.Instance).AsPart(), Spoken.ThenSeparator.Instance,
                new SpeechValues.MeterDistance("四十"), Action.Instance.CreateUse(Spoken.Right.Instance).AsPart()],
            [true, false, true, true]) { }

        internal override bool AllowsAlternativePart(int index) => index == 2;
    }

    internal sealed class ActionThen : SpeechTemplate
    {
        internal static ActionThen Instance { get; } = new();
        private ActionThen() : base(
            [Spoken.Left.Instance, SpeechComma.Instance, new SpeechValues.ThenMeters("五十"), Spoken.Right.Instance],
            [true, false, true, true]) { }
    }

    internal sealed class ActionThenImmediately : SpeechTemplate
    {
        internal static ActionThenImmediately Instance { get; } = new();
        private ActionThenImmediately() : base(
            [Spoken.Left.Instance, SpeechComma.Instance, Spoken.ThenImmediately.Instance, Spoken.Right.Instance],
            [true, false, false, true]) { }
    }

    internal sealed class ActionThenAdjacent : SpeechTemplate
    {
        internal static ActionThenAdjacent Instance { get; } = new();
        private ActionThenAdjacent() : base(
            [Spoken.Left.Instance, SpeechComma.Instance, Spoken.Then.Instance, Spoken.Destination.Instance],
            [true, false, false, true]) { }
    }

    internal sealed class ContinueKilometers : SpeechTemplate
    {
        internal static ContinueKilometers Instance { get; } = new();
        private ContinueKilometers() : base(
            [Spoken.CurrentRoad.Instance, SpeechComma.Instance, Spoken.ContinueDriving.Instance, new SpeechValues.KilometerDistance("四点五")],
            [false, false, false, true]) { }
    }

    internal sealed class ContinueMeters : SpeechTemplate
    {
        internal static ContinueMeters Instance { get; } = new();
        private ContinueMeters() : base(
            [Spoken.CurrentRoad.Instance, SpeechComma.Instance, Spoken.ContinueDriving.Instance, new SpeechValues.MeterDistance("八百")],
            [false, false, false, true]) { }
    }

    internal sealed class ContinueUntilPrompt : SpeechTemplate
    {
        internal static ContinueUntilPrompt Instance { get; } = new();
        private ContinueUntilPrompt() : base(
            [Spoken.ContinueUntilPrompt.Instance, SpeechComma.Instance, Spoken.DriveCurrentRoad.Instance],
            [false, false, false]) { }
    }

    internal sealed class RightOrdinalLane : SpeechTemplate
    {
        internal static RightOrdinalLane Instance { get; } = new();
        private RightOrdinalLane() : base(
            [new SpeechValues.LaneFromRight("第一、第三")],
            [true]) { }
    }

    internal sealed class LeftOrdinalLane : SpeechTemplate
    {
        internal static LeftOrdinalLane Instance { get; } = new();
        private LeftOrdinalLane() : base(
            [new SpeechValues.LaneFromLeft("第一、第三")],
            [true]) { }
    }

    internal sealed class NumberedJunction : SpeechTemplate
    {
        internal static NumberedJunction Instance { get; } = new();
        private NumberedJunction() : base(
            [new SpeechValues.NumberedJunction("三")],
            [true]) { }
    }

    internal sealed class StartJourneyKilometers : SpeechTemplate
    {
        internal static StartJourneyKilometers Instance { get; } = new();
        private StartJourneyKilometers() : base(
            [Spoken.StartJourney.Instance, SpeechComma.Instance, new SpeechValues.JourneyKilometers("一点二"), SpeechComma.Instance, new SpeechValues.JourneyDuration("两")],
            [false, false, true, false, true]) { }
    }

    internal sealed class StartJourneyMeters : SpeechTemplate
    {
        internal static StartJourneyMeters Instance { get; } = new();
        private StartJourneyMeters() : base(
            [Spoken.StartJourney.Instance, SpeechComma.Instance, new SpeechValues.JourneyMeters("三百"), SpeechComma.Instance, new SpeechValues.JourneyDuration("两")],
            [false, false, true, false, true]) { }
    }

    internal sealed class ReplanJourneyKilometers : SpeechTemplate
    {
        internal static ReplanJourneyKilometers Instance { get; } = new();
        private ReplanJourneyKilometers() : base(
            [Spoken.ReplanJourney.Instance, SpeechComma.Instance, new SpeechValues.JourneyKilometers("一点二"), SpeechComma.Instance, new SpeechValues.JourneyDuration("两")],
            [false, false, true, false, true]) { }
    }

    internal sealed class ReplanJourneyMeters : SpeechTemplate
    {
        internal static ReplanJourneyMeters Instance { get; } = new();
        private ReplanJourneyMeters() : base(
            [Spoken.ReplanJourney.Instance, SpeechComma.Instance, new SpeechValues.JourneyMeters("三百"), SpeechComma.Instance, new SpeechValues.JourneyDuration("一")],
            [false, false, true, false, true]) { }
    }

    internal sealed class CameraUncalibrated : SpeechTemplate
    {
        internal static CameraUncalibrated Instance { get; } = new();
        private CameraUncalibrated() : base(
            [Spoken.CameraUncalibrated.Instance, SpeechComma.Instance, Spoken.CameraDirectionUnknown.Instance, SpeechComma.Instance, Spoken.SlowDown.Instance],
            [false, false, false, false, false]) { }
    }

    internal sealed class CameraAtDistance : SpeechTemplate
    {
        internal static CameraAtDistance Instance { get; } = new();
        private CameraAtDistance() : base(
            [new SpeechValues.CameraDistance("两百"), SpeechComma.Instance, Spoken.Camera.Instance],
            [true, false, false]) { }
    }

    internal sealed class CameraAtDistanceWithLimit : SpeechTemplate
    {
        internal static CameraAtDistanceWithLimit Instance { get; } = new();
        private CameraAtDistanceWithLimit() : base(
            [new SpeechValues.CameraDistance("五百"), SpeechComma.Instance, Spoken.Camera.Instance, SpeechComma.Instance, new SpeechValues.CameraLimit("八十")],
            [true, false, false, false, true]) { }
    }

    internal sealed class CameraWithLimit : SpeechTemplate
    {
        internal static CameraWithLimit Instance { get; } = new();
        private CameraWithLimit() : base(
            [Spoken.Camera.Instance, SpeechComma.Instance, new SpeechValues.CameraLimit("八十")],
            [false, false, true]) { }
    }

    internal sealed class CitySoon : SpeechTemplate
    {
        internal static CitySoon Instance { get; } = new();
        private CitySoon() : base(
            [Spoken.CitySoon.Instance, SpeechComma.Instance, Spoken.CitySlowDown.Instance],
            [false, false, false]) { }
    }

    internal sealed class NamedCitySoon : SpeechTemplate
    {
        internal static NamedCitySoon Instance { get; } = new();
        private NamedCitySoon() : base(
            [Spoken.EnterSoon.Instance, new SpeechValues.CityName("巴黎"), SpeechComma.Instance, Spoken.CitySlowDown.Instance],
            [false, true, false, false]) { }
    }

    internal sealed class CityAtDistance : SpeechTemplate
    {
        internal static CityAtDistance Instance { get; } = new();
        private CityAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.CityGeneric.Instance, SpeechComma.Instance, Spoken.CitySlowDown.Instance],
            [true, false, false, false, false]) { }
    }

    internal sealed class NamedCityAtDistance : SpeechTemplate
    {
        internal static NamedCityAtDistance Instance { get; } = new();
        private NamedCityAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.Enter.Instance, new SpeechValues.CityName("巴黎"),
                SpeechComma.Instance, Spoken.CitySlowDown.Instance],
            [true, false, false, true, false, false]) { }
    }

    internal sealed class NarrowRoadSoon : SpeechTemplate
    {
        internal static NarrowRoadSoon Instance { get; } = new();
        private NarrowRoadSoon() : base(
            [Spoken.NarrowRoadSoon.Instance, SpeechComma.Instance, Spoken.NarrowRoadCaution.Instance],
            [false, false, false]) { }
    }

    internal sealed class NarrowRoadAtDistance : SpeechTemplate
    {
        internal static NarrowRoadAtDistance Instance { get; } = new();
        private NarrowRoadAtDistance() : base(
            [new SpeechValues.MeterAdvance("两百"), SpeechComma.Instance, Spoken.NarrowRoad.Instance, SpeechComma.Instance, Spoken.NarrowRoadCaution.Instance],
            [true, false, false, false, false]) { }
    }

    internal sealed class NavigationEnded : SpeechTemplate
    {
        internal static NavigationEnded Instance { get; } = new();
        private NavigationEnded() : base([Spoken.NavigationComplete.Instance], [false]) { }
    }

    internal sealed class DestinationNearby : SpeechTemplate
    {
        internal static DestinationNearby Instance { get; } = new();
        private DestinationNearby() : base(
            [Spoken.DestinationNearby.Instance, SpeechComma.Instance, Spoken.NavigationComplete.Instance],
            [false, false, false]) { }
    }

    internal sealed class NamedDestinationNearby : SpeechTemplate
    {
        internal static NamedDestinationNearby Instance { get; } = new();
        private NamedDestinationNearby() : base(
            [Spoken.Arrive.Instance, new SpeechValues.CompanyName("IKEA"), Spoken.Nearby.Instance,
                SpeechComma.Instance, Spoken.JourneyComplete.Instance],
            [false, true, false, false, false]) { }
    }

    internal sealed class NamedDestination : SpeechTemplate
    {
        internal static NamedDestination Instance { get; } = new();
        private NamedDestination() : base(
            [Spoken.Arrive.Instance, new SpeechValues.CompanyName("IKEA")],
            [false, true]) { }
    }

    internal sealed class FerryPassage : SpeechTemplate
    {
        internal static FerryPassage Instance { get; } = new();
        private FerryPassage() : base(
            [Spoken.Enter.Instance, new SpeechValues.FerryFrom("多佛"), SpeechComma.Instance,
                Spoken.TakeFerryTo.Instance, new SpeechValues.FerryTo("加来")],
            [false, true, false, false, true]) { }
    }

    internal sealed class FerryGeneric : SpeechTemplate
    {
        internal static FerryGeneric Instance { get; } = new();
        private FerryGeneric() : base(
            [Spoken.BoardFerry.Instance, SpeechComma.Instance, Spoken.FerryDirection.Instance],
            [false, false, false]) { }
    }
}
