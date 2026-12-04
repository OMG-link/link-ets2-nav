using System.Collections;
using TruckLib.Sii;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Probe;

internal static class RoadNavigationAudit
{
    private const double BaseWidth = 4.5;
    private const double WidthTolerance = 0.01;
    private const double Epsilon = 1e-8;

    private sealed class Totals
    {
        internal int Roads, ZeroLanes, Comparable, KnownCountries;
        internal double MaximumDifference;
        internal Dictionary<RoadLaneSource, int> LaneSources { get; } = [];
        internal Dictionary<string, int> OffsetFallbacks { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, int> Compatibility { get; } = new(StringComparer.Ordinal);
    }

    internal static int Run(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine("用法：audit-road-navigation <ETS2 安装目录>");
            return 0;
        }

        try
        {
            if (args.Length != 1) throw new ArgumentException("Expected the ETS2 installation directory.");
            AppContext.SetSwitch("LinkEts2Nav.NavigationOnly", true);
            using var mount = new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(args[0]));
            using var data = GameDataManager.FromMountedArchives(mount);
            var units = data.GetFiles("/def/world/")
                .Where(path => data.GetParent(path).TrimEnd('/') == "/def/world" && path.EndsWith(".sii", StringComparison.Ordinal)
                    && (Path.GetFileName(path).StartsWith("road_look", StringComparison.Ordinal)
                        || Path.GetFileName(path).StartsWith("traffic_lane", StringComparison.Ordinal)))
                .Order(StringComparer.Ordinal).SelectMany(path => data.GetSii(path).Units)
                .GroupBy(unit => unit.Name).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            var looks = units.Values.Where(unit => unit.Class == "road_look")
                .ToDictionary(unit => unit.Name.Split('.').Last(), StringComparer.Ordinal);
            var classes = units.Values.Where(unit => unit.Class == "traffic_lane_data")
                .Select(unit => Token(Values(unit, "speed_class").FirstOrDefault())).Where(value => value.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var totals = new Dictionary<bool, Totals> { [false] = new(), [true] = new() };
            var seen = new HashSet<ulong>();
            foreach (var navigation in data.AuditRoadNavigation(CancellationToken.None))
            {
                var road = navigation.Road;
                Require(seen.Add(road.Uid), navigation, "Duplicate road UID.");
                var total = totals[road.ShowInUiMap];
                total.Roads++;
                if (navigation.Country is not null) total.KnownCountries++;
                Verify(navigation, total, looks[road.RoadType.ToString()], units, classes);
            }

            foreach (var (visible, total) in totals)
            {
                Console.WriteLine($"ShowInUiMap={visible} roads={total.Roads} countries={total.KnownCountries} " +
                    $"zero-lane-roads={total.ZeroLanes} comparable-widths={total.Comparable} max-width-difference={total.MaximumDifference:G9} m");
                Console.WriteLine("  Lane sources " + string.Join(", ", total.LaneSources.OrderBy(p => p.Key)
                    .Select(p => $"{p.Key}={p.Value}")));
                Console.WriteLine("  Offset fallbacks " + string.Join(", ", total.OffsetFallbacks.OrderBy(p => p.Key)
                    .Select(p => $"{p.Key}={p.Value}")));
                Console.WriteLine("  Speed class compatibility " + string.Join(", ", total.Compatibility.OrderBy(p => p.Key)
                    .Select(p => $"{p.Key}={p.Value}")));
            }
            if (GameDataManager.ReadGameVersion(args[0])?.StartsWith("1.62.3.3", StringComparison.Ordinal) == true &&
                (totals[false].Roads != 139931 || totals[true].Roads != 118005 ||
                 totals[false].ZeroLanes != 15525 || totals[true].ZeroLanes != 9 ||
                 totals[false].Compatibility.GetValueOrDefault("un11_nar") != 41 ||
                 totals[false].OffsetFallbacks.GetValueOrDefault("blke10") != 4 ||
                 totals[true].OffsetFallbacks.GetValueOrDefault("blke10") != 3 ||
                 totals[true].OffsetFallbacks.GetValueOrDefault("ibe10") != 16))
                throw new InvalidDataException("The official 1.62.3.3 road coverage or focus counts changed.");
            Console.WriteLine($"Verified {seen.Count} native roads.");
            return seen.Count > 0 ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void Verify(RoadNavigationData navigation, Totals total, Unit lookDefinition,
        IReadOnlyDictionary<string, Unit> units, IReadOnlySet<string> classes)
    {
        var forward = navigation.Forward;
        var backward = navigation.Backward;
        var road = navigation.Road;
        string look = road.RoadType.ToString();
        Require(navigation.Points.Count >= 2 && ReferenceEquals(navigation.Points, forward.Points) &&
            backward.Points.SequenceEqual(navigation.Points.Reverse()), navigation, "Invalid directed sample views.");
        var widths = new[] { Width(forward), Width(backward) }.OfType<double>().ToArray();
        if (widths.Length == 2)
        {
            total.Comparable++;
            double difference = Math.Abs(widths[0] - widths[1]);
            total.MaximumDifference = Math.Max(total.MaximumDifference, difference);
            Require(difference <= WidthTolerance, navigation, "Directional widths exceed tolerance.");
        }
        int laneCount = forward.LaneCount + backward.LaneCount;
        if (laneCount == 0) total.ZeroLanes++;
        double expected = widths.Length > 0 ? widths.Average()
            : laneCount == 2 ? Math.Abs(forward.LaneCenterOffsets[0] - backward.LaneCenterOffsets[0]) : BaseWidth;
        Require(double.IsFinite(navigation.LaneWidth) && navigation.LaneWidth > 0 &&
            Math.Abs(expected - navigation.LaneWidth) <= Epsilon, navigation, "Invalid shared lane width.");

        Check(forward, road.LeftHandTraffic);
        Check(backward, !road.LeftHandTraffic);

        void Check(DirectedRoad direction, bool left)
        {
            var side = left ? road.Left : road.Right;
            string token = side.TrafficRule.ToString(), model = side.Variant.ToString();
            string suffix = left ? "left" : "right";
            string defaultRule = Token(Values(lookDefinition, "lane_variant_default").FirstOrDefault());
            string selected = token.Length == 0 ? defaultRule : token;
            var declared = Values(lookDefinition, "lane_variants").Select(reference => units[Token(reference)])
                .Where(variant => Token(Values(variant, "lane_variant").FirstOrDefault()) == selected).ToArray();
            var exactModel = declared.Where(variant => Values(variant, "model_variants").Select(Token).Contains(model)).ToArray();
            var variants = exactModel.Length > 0 ? exactModel :
                declared.Where(variant => Values(variant, "model_variants").Length == 0).ToArray();
            var layout = variants.FirstOrDefault() ?? lookDefinition;
            var expectedSource = variants.Length > 0 ? RoadLaneSource.TemplateVariant :
                declared.Length > 0 ? selected == defaultRule ? RoadLaneSource.Base : RoadLaneSource.ModelMismatch :
                token.Length == 0 ? RoadLaneSource.Base :
                classes.Contains(token) ? RoadLaneSource.SpeedClassCompatibility : RoadLaneSource.UndeclaredVariant;
            string lanesKey = "lanes_" + suffix, offsetKey = "lane_offsets_" + suffix;
            int expectedCount = Values(layout.Attributes.ContainsKey(lanesKey) ? layout : lookDefinition, lanesKey).Length;
            int offsetCount = Values(layout.Attributes.ContainsKey(offsetKey) ? layout : lookDefinition, offsetKey).Length;
            Require(direction.LaneCount == expectedCount && direction.LaneSource == expectedSource
                && direction.OffsetFallback == (offsetCount != 0 && offsetCount != expectedCount),
                navigation, $"{suffix} lane evidence for {token}/{model}: expected {expectedCount}/{expectedSource}/{offsetCount} offsets, " +
                    $"got {direction.LaneCount}/{direction.LaneSource}/fallback={direction.OffsetFallback}.");

            total.LaneSources[direction.LaneSource] = total.LaneSources.GetValueOrDefault(direction.LaneSource) + 1;
            var offsets = direction.LaneCenterOffsets;
            Require(offsets.Count == direction.LaneCount && offsets.All(double.IsFinite), navigation, "Invalid lane offsets.");
            RoadLaneRange? range = offsets.Count == 0 ? laneCount == 0 ? new(0, 0) : null
                : new(offsets.Min() - expected / 2, offsets.Max() + expected / 2);
            Require(range.HasValue == direction.Range.HasValue &&
                (range is not {} computed || direction.Range is {} actual &&
                    Math.Abs(computed.Minimum - actual.Minimum) <= Epsilon &&
                    Math.Abs(computed.Maximum - actual.Maximum) <= Epsilon), navigation, "Invalid lane range.");
            if (direction.OffsetFallback)
            {
                total.OffsetFallbacks[look] = total.OffsetFallbacks.GetValueOrDefault(look) + 1;
                Require(offsets.Zip(offsets.Skip(1)).All(pair =>
                    Math.Abs(Math.Abs(pair.First - pair.Second) - BaseWidth) <= Epsilon),
                    navigation, "A mismatched offset array changed the base spacing.");
            }
            if (direction.LaneSource == RoadLaneSource.SpeedClassCompatibility)
            {
                total.Compatibility[look] = total.Compatibility.GetValueOrDefault(look) + 1;
                Require(direction.SpeedClass == token && token.Length != 0, navigation, "Inconsistent speed-class fallback.");
            }
            if (direction.LaneSource == RoadLaneSource.ModelMismatch)
                Require(direction.SpeedClass is null, navigation, "A model mismatch received a compatibility speed class.");
        }
    }

    private static object[] Values(Unit unit, string name)
        => unit.Attributes.TryGetValue(name, out var value)
            ? (object)value is IEnumerable list and not string ? list.Cast<object>().ToArray() : [(object)value] : [];

    private static string Token(object? value) => value is TruckLib.Token token ? token.ToString() :
        (value?.GetType().GetProperty("Value")?.GetValue(value) ?? value)?.ToString()?.Trim('"') ?? "";

    private static double? Width(DirectedRoad direction) => direction.LaneCount < 2 ? null :
        (direction.LaneCenterOffsets.Max() - direction.LaneCenterOffsets.Min()) / (direction.LaneCount - 1);

    private static void Require(bool condition, RoadNavigationData navigation, string error)
    {
        if (!condition) throw new InvalidDataException($"Road {navigation.Road.Uid:X16} ({navigation.Road.RoadType}): {error}");
    }
}
