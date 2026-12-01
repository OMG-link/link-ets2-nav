using System.Diagnostics;
using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Probe;

internal static class SignAssociationAudit
{
    private const string Usage = "用法：audit-sign-associations [--cache <缓存目录> | --projection <投影审计缓存目录>] <ETS2 安装目录> [game.log.txt]";

    internal static int Run(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        try
        {
            string mode = args.FirstOrDefault() ?? "";
            bool useCache = mode is "--cache" or "--projection";
            if (args.Length < (useCache ? 3 : 1) || args.Length > (useCache ? 4 : 2))
                throw new ArgumentException(Usage);
            string? cacheDirectory = useCache ? args[1] : null;
            if (useCache) args = args[2..];
            AppContext.SetSwitch("LinkEts2Nav.NavigationOnly", true);
            if (mode != "--cache")
            {
                VerifyBoundaries();
                VerifyCachePublication();
                VerifyProjectionRules();
                VerifyLocators();
            }
            using var mount = args.Length == 2
                ? OfficialArchiveMount.FromGameLog(args[0], File.ReadLines(args[1]))
                : new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(args[0]));
            using var data = cacheDirectory is null ? new GameDataManager(mount.FileSystem, mount.ActiveModPaths)
                : GameDataManager.FromMountedArchives(mount, cacheDirectory);
            var clock = Stopwatch.StartNew();
            if (useCache)
            {
                var index = data.PrepareSignAssociations(CancellationToken.None, Console.WriteLine);
                Console.WriteLine($"Initialization: {clock.Elapsed.TotalSeconds:F3}s, " +
                    $"{Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0:F1} MiB peak, {index.Pairs.Count} pairs.");
                if (mode == "--projection") VerifyNativeProjection(data);
                return 0;
            }
            var input = SignAssociationMap.Read(data, CancellationToken.None);
            Console.WriteLine($"Map read: {clock.Elapsed.TotalSeconds:F3}s");
            clock.Restart();
            var signs = input.ReadSignPositions(CancellationToken.None);
            var shapes = input.ReadComponentShapes(CancellationToken.None).Where(shape => shape.Lines.Length > 0).ToArray();
            var grid = new SignComponentGrid(shapes, CancellationToken.None);
            Console.WriteLine($"Geometry and grid: {clock.Elapsed.TotalSeconds:F3}s");
            clock.Restart();
            var actual = grid.Match(signs, CancellationToken.None).ToHashSet();
            Console.WriteLine($"Grid match: {clock.Elapsed.TotalSeconds:F3}s");
            clock.Restart();
            var oracle = shapes.Select(shape => new OracleComponent(shape)).ToArray();
            var expected = signs.AsParallel().SelectMany(sign => oracle
                .Where(component => component.Contains(sign.Position))
                .Select(component => new SignComponentPair(sign.Id, component.Uid))).ToHashSet();
            Console.WriteLine($"Exhaustive match: {clock.Elapsed.TotalSeconds:F3}s");
            if (!actual.SetEquals(expected))
                throw new InvalidDataException($"Missing pairs: {expected.Except(actual).Count()}. Extra pairs: {actual.Except(expected).Count()}.");
            Console.WriteLine($"Map {GameDataManager.ReadGameVersion(args[0])}, {signs.Length} signs ({signs.Count(s => s.Id.Locator >= 0)} PPD), " +
                $"{shapes.Length} components, {actual.Count} equal pairs, {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0:F1} MiB peak.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"标牌关联扫描失败。{ex}");
            return 1;
        }
    }

    private static void VerifyBoundaries()
    {
        var shapes = new SignComponentShape[]
        {
            new(1, [[new(-146, 0, -128), new(-146, 0, -100)]]),
            new(2, [[new(3990, 0, 128), new(4010, 0, 128)]]),
            new(3, [[new(0, 0, 0), new(0, 0, 1)], [new(100, 0, 0), new(100, 0, 1)]])
        };
        var signs = new SignPosition[]
        {
            new(new(101), new(-128, 500, -128)),
            new(new(102), new(MathF.BitIncrement(-128), 0, -128)),
            new(new(103), new(4002, 0, 146)),
            new(new(104), new(50, 0, 0)),
            new(new(105, 0), new(4002, 0, 146))
        };
        var expected = new SignComponentPair[] { new(new(101), 1), new(new(103), 2), new(new(105, 0), 2) };
        Require(new SignComponentGrid(shapes, CancellationToken.None).Match(signs, CancellationToken.None).SequenceEqual(expected),
            "Grid line, negative coordinate, 18 m, sector crossing or polyline breaks changed.");
    }

    private static void VerifyCachePublication()
    {
        string root = Path.Combine(Path.GetTempPath(), $"sign-association-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            int identity = 1, builds = 0;
            byte[] Fingerprint() { var bytes = new byte[32]; bytes[0] = (byte)identity; return bytes; }
            SignComponentPair[] Build() { builds++; return [new(new(1), (ulong)builds + 1)]; }
            SignComponentAssociations Open(int version = 1, bool forceRebuild = false) => SignComponentAssociations.OpenOrBuild(
                root, Fingerprint, Build, CancellationToken.None, version: version, forceRebuild: forceRebuild);
            var index = Open();
            Require(index.Components(new(1)).SequenceEqual([2UL]) && index.Signs(2).SequenceEqual([new SignIdentity(1)])
                && !index.Signs(3).Any(), "Sign association cache queries returned incorrect IDs.");
            _ = Open();
            Require(builds == 1, "The same map and build version should reuse the cache.");
            Require(Open(forceRebuild: true).Components(new(1)).SequenceEqual([3UL]) && builds == 2,
                "Forced preparation reused existing association pairs.");
            Require(Open().Components(new(1)).SequenceEqual([3UL]) && builds == 2,
                "The forced rebuild did not publish reusable association pairs.");
            identity++;
            _ = Open();
            _ = Open(2);
            Require(builds == 4, "Map identity or build-version change failed to invalidate the cache.");

            void Fails<T>(Action operation) where T : Exception
            {
                int before = Directory.GetFiles(root).Length;
                try { operation(); }
                catch (T)
                {
                    Require(Directory.GetFiles(root).Length == before, "Failed cache preparation left a published or temporary file.");
                    return;
                }
                throw new InvalidDataException($"Expected {typeof(T).Name} from failed cache preparation.");
            }

            identity++;
            Fails<IOException>(() => SignComponentAssociations.OpenOrBuild(root, Fingerprint,
                () => throw new IOException("Fixture read error."), CancellationToken.None));
            Fails<InvalidDataException>(() => SignComponentAssociations.OpenOrBuild(root, Fingerprint,
                Build, CancellationToken.None, validate: _ => throw new InvalidDataException("Fixture lookup validation error.")));
            Fails<InvalidDataException>(() => SignComponentAssociations.OpenOrBuild(root, Fingerprint,
                () => { identity++; return Build(); }, CancellationToken.None));
            using var stop = new CancellationTokenSource();
            Fails<OperationCanceledException>(() => SignComponentAssociations.OpenOrBuild(root, Fingerprint,
                Build, stop.Token, validate: _ => stop.Cancel()));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void VerifyProjectionRules()
    {
        var a = new DirectedRoad("0000000000000001", 1, 2, [new(0, 0, 0), new(30, 0, 0)]);
        var b = new DirectedRoad("0000000000000002", 3, 4, [new(0, 0, 2), new(30, 0, 2)]);
        var p = new DirectedRoad("prefab:0000000000000003:0:1", 5, 6, [new(40, 0, 0), new(55, 0, 0), new(65, 0, 1)]);
        var q = new DirectedRoad("prefab:0000000000000003:0:2", 5, 7, [new(40, 0, 0), new(55, 0, 0), new(65, 0, -1)]);
        PrefabLanePath Lane(DirectedRoad path) => new(3, path.StartNodeUid, path.EndNodeUid,
            0, 0, 0, 0, 1, 1, [0], path.Points, RouteGeometry.Length(path));
        p = p with { LanePaths = [Lane(p)] };
        q = q with { LanePaths = [Lane(q)] };

        var signs = new LimitSign[]
        {
            new("0000000000000100", new(10, 0, 1), Vector3.UnitX, false, new(SetKph: 50)),
            new("0000000000000101", new(50, 0, 0), Vector3.UnitX, false, new(Reset: true))
        };
        var limits = new SpeedLimitData(new Dictionary<ulong, LimitRoad>
        {
            [1] = new(a, null) { ReverseTraffic = false },
            [2] = new(b, null) { ReverseTraffic = false }
        }, signs, [], new Dictionary<string, TruckSpeedLimit>(), null);
        IEnumerable<ulong> Candidates(LimitSign sign) => sign == signs[0] ? [2UL, 1UL] : [3UL];
        var full = ProjectedSignBuilder.Build(limits, [p, q]);
        var indexed = ProjectedSignBuilder.BuildAssociated(limits, [q, p], Candidates, new HashSet<ulong> { 1, 2, 3 }, CancellationToken.None);
        foreach (var edge in new[] { a, b, p, q })
            CompareEdge(full, indexed, edge, _ => true);
        Require(full.Diagnostics.Order().SequenceEqual(indexed.Diagnostics.Order()) &&
            indexed.SignProjections!.On(a).Single().Action.Unsupported && indexed.SignProjections.On(b).Count == 0 &&
            indexed.SignProjections.On(p).Single().Action.Reset && indexed.SignProjections.On(q).Single().Action.Reset,
            "Parallel-road competition or shared-entry prefab projection changed.");
        var justRoad = ProjectedSignBuilder.BuildAssociated(limits, [p, q], Candidates, new HashSet<ulong> { 1 }, CancellationToken.None);
        CompareEdge(full, justRoad, a, _ => true);
        Require(!justRoad.SignProjections!.Contains(b), "A competitor outside the requested scope was marked ready.");
    }

    private static void VerifyLocators()
    {
        var descriptor = new TruckLib.Models.Ppd.PrefabDescriptor
        {
            Nodes =
            [
                new() { Position = Vector3.Zero, Direction = -Vector3.UnitZ },
                new() { Position = new(10, 0, 0), Direction = -Vector3.UnitZ }
            ],
            Signs =
            [
                new() { Position = new(2, 3, 4), Rotation = Quaternion.Identity, Model = new TruckLib.Token("limit") },
                new() { Position = new(6, 3, 4), Rotation = Quaternion.Identity, Model = new TruckLib.Token("limit") }
            ]
        };
        var prefab = new Prefab
        {
            Uid = 50,
            Nodes = [new Node { Uid = 51, Position = new(-8000, 50, 200) },
                new Node { Uid = 52, Position = new(-8000, 50, 210) }]
        };
        var locators = SignAssociationMap.ReadLocators(prefab, descriptor).ToArray();
        Require(locators[0].Id == new SignIdentity(50, 0) && locators[1].Id == new SignIdentity(50, 1)
            && locators[0].Id != new SignIdentity(50) && locators[0].Model == "limit"
            && Vector3.Distance(locators[0].Position, new(-8004, 53, 202)) < 0.001f
            && Vector3.Distance(locators[1].Position, new(-8004, 53, 206)) < 0.001f
            && Vector3.Distance(locators[0].Direction, Vector3.UnitX) < 0.001f, "The PPD locator identities or world poses changed.");

        var raw = locators[0];
        var embedded = new LimitSign(raw.Id.ToString(), raw.Position, raw.Direction, false, new(SetKph: 50));
        var mapId = new SignIdentity(60);
        var map = embedded with { Id = mapId.ToString() };
        AssociatedSignProjection.ResolvedSign[] Both(LimitSign mapSign) =>
            [new(raw.Id, raw.Model, embedded), new(mapId, raw.Model, mapSign)];
        Require(AssociatedSignProjection.WithoutDuplicateLocators(Both(map)).Single().Id == mapId
            && AssociatedSignProjection.WithoutDuplicateLocators(Both(map with { Position = map.Position + Vector3.UnitX })).Length == 2
            && AssociatedSignProjection.WithoutDuplicateLocators(Both(map with { TemplateOverride = true })).Length == 2,
            "PPD and map sign duplicates were not distinguished by their placement and rule evidence.");
    }

    private static void VerifyNativeProjection(GameDataManager data)
    {
        var token = CancellationToken.None;
        var associations = data.PrepareSignAssociations(token);
        int mapEvents = 0, locatorEvents = 0, comparedEdges = 0, crossSector = 0, reorderedSectors = 0;
        foreach (var center in new Vector3[] { new(-39890, 0, -11755), new(23090, 0, -9245), new(0, 0, 0), new(-102, 0, 6537) })
        {
            var sectors = NearbyCameraScanner.SectorsNear(center, 1300);
            var snapshot = new NearbyCameraScanner(data).ReadNearby(center, 1200, token,
                MapScanCoverage.FromRecordedSectors(center, sectors));
            var current = snapshot.Map.MapItems.Values.Where(item => item is Road or Prefab).Select(item => item.Uid).ToHashSet();
            var ids = current.SelectMany(associations.Signs).Distinct().Order().ToArray();
            if (ids.Length == 0) continue;
            var owners = ids.SelectMany(associations.Components).Concat(current).ToHashSet();
            var source = data.ReadSignInputs(owners.Order(), ids, token);
            crossSector += owners.Count(uid => !current.Contains(uid));
            if (source.Sectors.Count > 1 && reorderedSectors == 0)
            {
                var reversedReads = data.ReadSignInputs(owners.OrderDescending(), ids.Reverse(), token);
                if (!source.Sectors.Keys.SequenceEqual(reversedReads.Sectors.Keys))
                {
                    foreach (var item in source.MapItems.Values)
                    {
                        var reorderedItem = reversedReads.MapItems.GetValueOrDefault(item.Uid);
                        Require(reorderedItem is not null && reorderedItem.GetType() == item.GetType()
                            && HostMapView.NodesOf(item).Select(node => (node.Uid, node.Position, node.Rotation))
                                .SequenceEqual(HostMapView.NodesOf(reorderedItem).Select(node => (node.Uid, node.Position, node.Rotation))),
                            $"Sector read order changed the placement for {item.Uid:X16}.");
                    }
                    reorderedSectors = source.Sectors.Count;
                }
            }
            var prefabPaths = AssociatedSignProjection.BuildPrefabPaths(data, source, owners, token).ToArray();
            var mapSigns = LoadedMapItems.Enumerate(source.MapItems.Values).OfType<Sign>().OrderBy(sign => sign.Uid)
                .Select(data.SpeedLimits.ReadSign).OfType<LimitSign>().ToArray();
            var legacyData = data.SpeedLimits.Build(source, mapSigns, token, null, []);
            legacyData = legacyData with { Roads = legacyData.Roads.OrderBy(pair => pair.Key).ToDictionary() };
            var legacy = ProjectedSignBuilder.Build(legacyData, prefabPaths.OrderBy(edge => edge.Id, StringComparer.Ordinal).ToArray(), token);
            var legacyPaths = prefabPaths.ToDictionary(LimitEdgeKey.Of);
            var expectedSignIds = mapSigns.Select(sign => sign.Id).ToHashSet(StringComparer.Ordinal);
            var legacyDiagnostics = legacy.Diagnostics.Order(StringComparer.Ordinal);
            var nativeMapDiagnostics = snapshot.SpeedLimits.Diagnostics.Where(line => expectedSignIds.Contains(line[(line.LastIndexOf(' ') + 1)..]))
                .Order(StringComparer.Ordinal);
            Require(legacyDiagnostics.SequenceEqual(nativeMapDiagnostics), "Native map sign diagnostics differ from the legacy projection.");
            var reversed = new NativeMap();
            foreach (var item in snapshot.Map.MapItems.Values.Reverse()) reversed.MapItems.Add(item.Uid, item);
            var reordered = new AssociatedSignProjection.Window(data, reversed, token).Build(snapshot.PrefabPaths.Reverse().ToArray(), [], token);
            Require(snapshot.SpeedLimits.Diagnostics.SequenceEqual(reordered.Diagnostics), "Window order changed sign diagnostics.");

            using var navigation = new RoadPathSource(snapshot);
            var edges = navigation.GetNavigationGraph().Where(edge => current.Contains(ProjectedSignBuilder.ComponentOf(edge))).ToArray();
            foreach (var edge in edges)
            {
                CompareEdge(snapshot.SpeedLimits, reordered, edge, _ => true);
                CompareEdge(legacy, snapshot.SpeedLimits, edge, expectedSignIds.Contains,
                    legacyPaths.GetValueOrDefault(LimitEdgeKey.Of(edge)));
                comparedEdges++;
                foreach (var sign in snapshot.SpeedLimits.SignProjections!.On(edge))
                {
                    if (sign.SignId.StartsWith("ppd:", StringComparison.Ordinal)) locatorEvents++;
                    else mapEvents++;
                }
            }
            foreach (var edge in edges.Where(edge => snapshot.SpeedLimits.SignProjections!.On(edge).Count != 0)
                .DistinctBy(ProjectedSignBuilder.ComponentOf).Take(3))
            {
                ulong component = ProjectedSignBuilder.ComponentOf(edge);
                var minimal = new NativeMap();
                minimal.MapItems.Add(component, snapshot.Map.MapItems[component]);
                var result = new AssociatedSignProjection.Window(data, minimal, token).Build(
                    snapshot.PrefabPaths.Where(path => ProjectedSignBuilder.ComponentOf(path) == component).ToArray(), [], token);
                CompareEdge(snapshot.SpeedLimits, result, edge, _ => true);
            }
        }
        Require(mapEvents > 0 && locatorEvents > 0 && comparedEdges > 0 && crossSector > 0 && reorderedSectors > 1,
            "The mounted-map fixtures did not exercise map signs, PPD signs and cross-sector competitors.");
        Console.WriteLine($"Native projection: {comparedEdges} edges, {mapEvents} map sign events, " +
            $"{locatorEvents} PPD events, {crossSector} supplemental competitors, {reorderedSectors} sectors read in different orders.");
    }

    private static void CompareEdge(SpeedLimitData expected, SpeedLimitData actual, DirectedRoad edge, Func<string, bool> include,
        DirectedRoad? expectedEdge = null)
    {
        expectedEdge ??= edge;
        Check(expectedEdge, edge);
        foreach (var lane in edge.LanePaths)
        {
            var expectedLane = expectedEdge.LanePaths.SingleOrDefault(candidate =>
                candidate.EntryLane == lane.EntryLane && candidate.ExitLane == lane.ExitLane &&
                candidate.CurveIndices.SequenceEqual(lane.CurveIndices));
            if (expectedLane is not null)
                Check(expectedEdge with { ObservedLane = expectedLane }, edge with { ObservedLane = lane });
        }
        void Check(DirectedRoad reference, DirectedRoad visit)
        {
            var a = expected.SignProjections!.On(reference).Where(sign => include(sign.SignId));
            var b = actual.SignProjections!.On(visit).Where(sign => include(sign.SignId));
            Require(a.SequenceEqual(b), $"Different sign events on {LimitEdgeKey.Of(visit)}, lane {visit.ObservedLane?.EntryLane}: "
                + $"{string.Join(", ", a)} / {string.Join(", ", b)}.");
        }
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

    private readonly struct OracleComponent
    {
        internal readonly ulong Uid;
        private readonly float minX, minZ, maxX, maxZ;
        private readonly Vector2[][] lines;

        internal OracleComponent(SignComponentShape shape)
        {
            Uid = shape.Uid;
            lines = shape.Lines;
            minX = lines.Min(line => line.Min(p => p.X));
            minZ = lines.Min(line => line.Min(p => p.Y));
            maxX = lines.Max(line => line.Max(p => p.X));
            maxZ = lines.Max(line => line.Max(p => p.Y));
        }

        internal bool Contains(Vector3 p)
        {
            // Enumerate every component. Its unexpanded bounds can prove a miss
            // on either axis without testing the individual segments.
            double x = p.X, z = p.Z;
            if (x + 18 < minX || x - 18 > maxX || z + 18 < minZ || z - 18 > maxZ) return false;
            foreach (var line in lines)
            for (int i = 1; i < line.Length; i++)
            {
                var a = line[i - 1];
                var b = line[i];
                double u = b.X - (double)a.X, v = b.Y - (double)a.Y;
                double ax = x - a.X, az = z - a.Y;
                double squared = u * u + v * v, station = ax * u + az * v;
                if (station <= 0)
                {
                    if (ax * ax + az * az <= 324) return true;
                }
                else if (station >= squared)
                {
                    double bx = x - b.X, bz = z - b.Y;
                    if (bx * bx + bz * bz <= 324) return true;
                }
                else
                {
                    double cross = ax * v - az * u;
                    if (cross * cross <= 324 * squared) return true;
                }
            }
            return false;
        }
    }
}
