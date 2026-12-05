using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;
using TruckLib.Sii;

namespace LinkEts2Nav.Probe;

internal static class RoadNavigationAudit
{
    private const double BaseWidth = 4.5;
    private const double WidthTolerance = 0.01;
    private const double Epsilon = 1e-8;
    private const double InterfaceTolerance = 0.02;

    // Official 1.62.3.3 witnesses: road UID -> (common node UID, prefab UID).
    private static readonly IReadOnlyDictionary<ulong, (ulong Node, ulong Prefab)> Interfaces =
        new Dictionary<ulong, (ulong Node, ulong Prefab)>
        {
            [0x3437BE88074700AF] = (0x3437BE885D070284, 0x3437BE88D4C7010F), // ger2
            [0x3437BE8808470154] = (0x3437BE881C87033A, 0x3437BE880087018E), // ger13
            [0x3437BE880CC7010D] = (0x3437BE88C30702EC, 0x3437BE8815870155), // ger17
            [0x54CE3603490F0B7E] = (0x54CE36028D0F398A, 0x54CE3601900F0B7D), // ger19
            [0x42BF29E020CFC8E6] = (0x42BF29E8504FD80C, 0x42BF29E0F60FB6B1), // ger28
            [0x002935DE02403564] = (0x002935DE25003543, 0x283FDF44884D0001), // ger1
            [0x01BDB1C7061B00C7] = (0x01EE3897C41800F4, 0x51A46F58A08D0001), // un12
            [0x010623C4FF950017] = (0x540024DA98A70003, 0x540024DA38A70001), // un21
            [0x23E6E64C52860044] = (0x23E6E64C290600B0, 0x23E6E64C7FC60041), // balt36
            [0x2D9B0E58E6450002] = (0x2D9B23803BC50000, 0x2CB84A5892850001), // blke39
            [0x341D71E08C160001] = (0x3894E44871D60003, 0x3894E448ED960001), // ibe35
            [0x002935DE1410A2EE] = (0x002935DE8060A2EF, 0x002935DECE40A2F0), // look17
            [0x42BF29E0944F9C3B] = (0x42BF29E8B2CFB368, 0x42BF29E0020F9D2A), // ger27
            [0x002935DE00808FA0] = (0x002935DE01C08FA1, 0x002935DE03508FA2), // look3
            [0x2266DCB4D50D0001] = (0x2513466860860187, 0x25134668FE460029), // balt30
        };
    private const ulong Look27Road = 0x002935DE0420B3DE;

    private sealed record InterfacePorts(NativeLaneSide Ports, Vector3 Position, Vector3 Lateral, bool AtStart);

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
            bool baseline = GameDataManager.ReadGameVersion(args[0])?.StartsWith("1.62.3.3", StringComparison.Ordinal) == true;
            int interfaceCount = 0;
            double maximumInterfaceError = 0;
            foreach (var navigation in data.AuditRoadNavigation(CancellationToken.None))
            {
                var road = navigation.Road;
                Require(seen.Add(road.Uid), navigation, "Duplicate road UID.");
                var total = totals[road.ShowInUiMap];
                total.Roads++;
                if (navigation.Country is not null) total.KnownCountries++;
                InterfacePorts? ports = null;
                if (baseline && Interfaces.TryGetValue(road.Uid, out var witness))
                {
                    ports = ReadInterface(data, navigation, witness.Node, witness.Prefab);
                    interfaceCount++;
                }
                double interfaceError = Verify(navigation, total, looks[road.RoadType.ToString()], units, classes, ports);
                maximumInterfaceError = Math.Max(maximumInterfaceError, interfaceError);
                if (ports is not null)
                    Console.WriteLine($"PPD interface {road.RoadType} {road.Uid:X16}: max slot error {interfaceError:G6} m.");
                if (baseline && road.Uid == Look27Road)
                    Require(navigation.Direction(road.LeftHandTraffic).LaneCenterOffsets.SequenceEqual([2.25]) &&
                        navigation.Direction(!road.LeftHandTraffic).LaneCount == 0, navigation, "Invalid look27 estimate.");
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
            if (baseline &&
                (interfaceCount != Interfaces.Count || !seen.Contains(Look27Road) ||
                 totals[false].Roads != 139931 || totals[true].Roads != 118005 ||
                 totals[false].ZeroLanes != 15525 || totals[true].ZeroLanes != 9 ||
                 totals[false].Compatibility.GetValueOrDefault("un11_nar") != 41 ||
                 totals[false].OffsetFallbacks.GetValueOrDefault("blke10") != 4 ||
                 totals[true].OffsetFallbacks.GetValueOrDefault("blke10") != 3 ||
                 totals[true].OffsetFallbacks.GetValueOrDefault("ibe10") != 16))
                throw new InvalidDataException("The official 1.62.3.3 road coverage or focus counts changed.");
            if (baseline)
                Console.WriteLine($"Verified {interfaceCount} interfaces by PPD lane slot; max error {maximumInterfaceError:G6} m.");
            Console.WriteLine($"Verified {seen.Count} native roads.");
            return seen.Count > 0 ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static InterfacePorts ReadInterface(GameDataManager data, RoadNavigationData navigation,
        ulong nodeUid, ulong prefabUid)
    {
        var road = navigation.Road;
        bool atStart = road.Node.Uid == nodeUid;
        if ((atStart ? road.Node : road.ForwardNode) is not Node node || node.Uid != nodeUid)
            throw new InvalidDataException($"Road {road.Uid:X16} is missing interface node {nodeUid:X16}.");
        var prefab = new[] { node.BackwardItem, node.ForwardItem }.OfType<Prefab>().Single(p => p.Uid == prefabUid);
        string? resource = SignAssociationMap.Resource(data, prefab);
        var descriptor = data.GetPrefabNavigationDescription(prefab, resource)
            ?? throw new InvalidDataException($"Interface prefab {prefabUid:X16} is missing its PPD.");
        var sample = road.InterpolateCurve(atStart ? 0 : 1);
        var across = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, sample.Rotation));
        return new(NativeLaneSeamIndex.Ports(prefab, descriptor, nodeUid), sample.Position, across, atStart);
    }

    private static double Verify(RoadNavigationData navigation, Totals total, Unit lookDefinition,
        IReadOnlyDictionary<string, Unit> units, IReadOnlySet<string> classes, InterfacePorts? witness)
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

        return Math.Max(Check(forward, road.LeftHandTraffic, true), Check(backward, !road.LeftHandTraffic, false));

        double Check(DirectedRoad direction, bool left, bool isForward)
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
            var declaredOffsets = Values(layout.Attributes.ContainsKey(offsetKey) ? layout : lookDefinition, offsetKey);
            int offsetCount = declaredOffsets.Length;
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

            var ports = witness is null ? null : isForward != witness.AtStart ? witness.Ports.Inputs : witness.Ports.Outputs;
            if (ports is not null)
                Require(ports.Count == expectedCount, navigation, $"{suffix} PPD lane count differs from the road.");
            if (expectedCount == 0) return 0;
            var offsetDefinition = layout.Attributes.ContainsKey("road_offset") ? layout : lookDefinition;
            double roadOffset = Values(offsetDefinition, "road_offset").FirstOrDefault() is { } rawOffset ? Number(rawOffset) : 0;
            int sign = left ? -1 : 1;
            int firstSlot = laneCount == expectedCount ? (expectedCount + 1) / 2 : 0;
            double maximumError = 0;
            for (int slot = 0; slot < expectedCount; slot++)
            {
                double laneOffset = offsetCount == expectedCount ? LateralOffset(declaredOffsets[slot]) : 0;
                double correction = sign * (roadOffset + laneOffset);
                double expectedBase = sign * (slot - firstSlot + 0.5) * BaseWidth;
                Require(Math.Abs(offsets[slot] - correction - expectedBase) <= Epsilon,
                    navigation, $"{suffix} slot {slot} center {offsets[slot]:G9} m differs from expected " +
                    $"{expectedBase + correction:G9} m (base {expectedBase:G9} m, SII correction {correction:G9} m).");
                if (witness is null || ports is null) continue;
                var port = ports.Single(p => p.Slot == slot);
                double measuredBase = Vector3.Dot(port.Position - witness.Position, witness.Lateral) - correction;
                double error = Math.Abs(measuredBase - expectedBase);
                Require(error <= InterfaceTolerance, navigation,
                    $"{suffix} PPD slot {slot} base center {measuredBase:G6} m differs from {expectedBase:G6} m by {error:G6} m.");
                maximumError = Math.Max(maximumError, error);
            }
            return maximumError;
        }
    }

    private static double LateralOffset(object value) => value switch
    {
        Vector2 vector => Number(vector.X),
        ITuple { Length: 2 } tuple when tuple[0] is { } lateral => Number(lateral),
        _ => throw new InvalidDataException($"Invalid lateral offset {value}.")
    };

    private static double Number(object value) => double.Parse(
        Convert.ToString(value.GetType().GetProperty("Value")?.GetValue(value) ?? value, CultureInfo.InvariantCulture)!,
        CultureInfo.InvariantCulture);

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
