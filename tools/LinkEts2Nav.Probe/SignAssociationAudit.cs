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
                if (mode == "--projection")
                {
                    VerifyNativeSpeedSign(data);
                    VerifyNativeProjection(data);
                }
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
            // Compare a deterministic sample with unindexed enumeration in the same
            // natural component order, including shapes that straddle native sectors.
            var sample = signs.Where((_, ordinal) => ordinal % 1021 == 0).ToArray();
            var sampledIds = sample.Select(sign => sign.Id).ToHashSet();
            var expected = sample.AsParallel().Select(sign =>
            {
                ulong owner = 0;
                double score = double.PositiveInfinity;
                foreach (var shape in shapes)
                {
                    var bounds = shape.Bounds;
                    if (sign.Position.X < bounds.MinX || sign.Position.X > bounds.MaxX ||
                        sign.Position.Z < bounds.MinZ || sign.Position.Z > bounds.MaxZ) continue;
                    if (!shape.WithinRadius(sign.Position) || shape.Reference(sign) is not { } reference ||
                        reference.Score >= score) continue;
                    owner = shape.Uid;
                    score = reference.Score;
                }
                return new SignComponentPair(sign.Id, owner);
            }).Where(pair => pair.Component != 0).ToHashSet();
            Require(expected.SetEquals(actual.Where(pair => sampledIds.Contains(pair.Sign))),
                "The grid and unindexed enumeration selected different owners.");
            Console.WriteLine($"Map {GameDataManager.ReadGameVersion(args[0])}, {signs.Length} signs, " +
                $"{shapes.Length} components, {actual.Count} owned signs, {sample.Length} exhaustive comparisons.");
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
            new(1, [[new(-140.5f, 0, -128), new(-140.5f, 0, -100)]]),
            new(2, [[new(3990, 0, 128), new(4010, 0, 128)]]),
            new(3, [[new(0, 0, 0), new(0, 0, 1)], [new(100, 0, 0), new(100, 0, 1)]])
        };
        var signs = new SignPosition[]
        {
            new(new(101), new(-128, 5.5f, -128), Vector3.UnitZ),
            new(new(102), new(MathF.BitIncrement(-128), 0, -128), Vector3.UnitZ),
            new(new(103), new(4002, 0, 140.5f), Vector3.UnitX),
            new(new(104), new(50, 0, 0), Vector3.UnitZ),
            new(new(105, 0), new(4002, -1.6f, 140.5f), Vector3.UnitX)
        };
        var expected = new SignComponentPair[] { new(new(101), 1), new(new(103), 2), new(new(105, 0), 2) };
        Require(new SignComponentGrid(shapes, CancellationToken.None).Match(signs, CancellationToken.None).SequenceEqual(expected),
            "Grid boundary, negative coordinates, 12.5 m, sector crossing or polyline breaks changed.");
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
        var sign = new SignPosition(new(0x101), new(10, 0, 1), Vector3.UnitX);
        var near = new SignComponentShape(1, [[new(0, 0, 1), new(30, 0, 1)]]);
        var far = new SignComponentShape(2, [[new(0, 0, 5), new(30, 0, 5)]]);
        var tie = new SignComponentShape(3, [[new(0, 0, 5), new(30, 0, 5)]]);
        var grid = new SignComponentGrid([near, tie, far], CancellationToken.None);
        Require(grid.Match([sign], CancellationToken.None).Single().Component == 3,
            "Component competition must prefer lower scores, with natural order breaking ties.");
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
        int mapEvents = 0, locatorEvents = 0, comparedEdges = 0, awaited = 0, stillPending = 0;
        var signCameras = new HashSet<string>(StringComparer.Ordinal);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        const ulong fieldRoad = 0x37F79C640B820015;
        const ulong fieldSign = 0x3888200C13420000;
        Require(associations.Components(new(fieldSign)).SequenceEqual([fieldRoad]),
            "The Tordesillas sign owner differs from the surveyed north-east road.");
        bool fieldChecked = false;
        foreach (var center in new Vector3[] { new(-69435, 22, 42306), new(-39890, 0, -11755),
            new(23090, 0, -9245), new(0, 0, 0), new(-102, 0, 6537), new(29196, 42, -97257) })
        {
            var sectors = NearbyCameraScanner.SectorsNear(center, 1300);
            var coverage = MapScanCoverage.FromRecordedSectors(center, sectors);
            var rawWindow = data.ReadWindow(sectors);
            long publishedReads = data.Statistics.ResourceReads;
            _ = new AssociatedSignProjection.Window(data, rawWindow, data.Map.CaptureObjects(), token);
            Require(publishedReads == data.Statistics.ResourceReads, "Resolving owner dependencies after normal publication opened a resource.");
            var initial = new NearbyCameraScanner(data).ReadNearby(center, 1200, token, coverage);
            awaited += initial.PendingSignProjections.Count;
            var middle = NativeMap.GetSectorOfCoordinate(center);
            var neighbors = Enumerable.Range(-2, 5).SelectMany(x => Enumerable.Range(-2, 5)
                .Select(z => new SectorCoordinate(middle.X + x, middle.Z + z))).Except(sectors);
            data.ReadWindow(neighbors);
            var snapshot = new NearbyCameraScanner(data).ReadNearby(center, 1200, token, coverage);
            stillPending += snapshot.PendingSignProjections.Count;
            var published = snapshot.PublishedObjects!;
            foreach (var camera in snapshot.Cameras.Where(camera => camera.ActivePartVerified))
            {
                int split = camera.Id.IndexOf(':');
                if (split > 0 && ulong.TryParse(camera.Id.AsSpan(0, split), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out ulong source) && published.Item(source) is Sign)
                    signCameras.Add(camera.Id);
            }
            var reversed = new NativeMap();
            foreach (var item in snapshot.Map.MapItems.Values.Reverse()) reversed.MapItems.Add(item.Uid, item);
            long reads = data.Statistics.ResourceReads;
            var reordered = new AssociatedSignProjection.Window(data, reversed, published, token)
                .Build(snapshot.PrefabPaths.Reverse().ToArray(), [], token);
            Require(data.Statistics.ResourceReads == reads, "Projection over published data opened a resource.");
            Require(snapshot.SpeedLimits.Diagnostics.SequenceEqual(reordered.Diagnostics), "Window order changed sign diagnostics.");

            using var navigation = new RoadPathSource(snapshot);
            var index = snapshot.SpeedLimits.SignProjections!;
            foreach (var edge in navigation.GetNavigationGraph().Where(index.Contains)
                .OrderBy(edge => edge.Id, StringComparer.Ordinal).ThenBy(edge => edge.StartNodeUid).ThenBy(edge => edge.EndNodeUid))
            {
                var result = index.On(edge);
                var reference = index.ReferenceOrOriginal(edge);
                Require(result.SequenceEqual(reordered.SignProjections!.On(edge)) &&
                    reference.Points.SequenceEqual(reordered.SignProjections.ReferenceOrOriginal(edge).Points),
                    $"Window order changed passage {LimitEdgeKey.Of(edge)}.");
                foreach (var lane in edge.LanePaths)
                    Require(index.OnLane(edge, lane.EntryLane, lane.ExitLane)
                        .SequenceEqual(reordered.SignProjections.OnLane(edge, lane.EntryLane, lane.ExitLane)),
                        $"Window order changed lane slots {lane.EntryLane}/{lane.ExitLane} on {LimitEdgeKey.Of(edge)}.");
                comparedEdges++;
                hash.AppendData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    new { edge.Id, edge.StartNodeUid, edge.EndNodeUid, reference.Points, Events = result }, ReplayFixture.Json));
                foreach (var sign in result)
                {
                    if (sign.SignId.StartsWith("ppd:", StringComparison.Ordinal)) locatorEvents++;
                    else mapEvents++;
                    if (sign.SignId != fieldSign.ToString("X16")) continue;
                    var heading = reference.Points[^1] - reference.Points[0];
                    Require(ProjectedSignBuilder.ComponentOf(edge) == fieldRoad && heading.X > 0 && heading.Z < 0,
                        "The surveyed Tordesillas sign does not project on the north-east traversal.");
                    fieldChecked = true;
                }
            }
        }
        Require(mapEvents > 0 && locatorEvents > 0 && awaited > 0 && fieldChecked && signCameras.Count > 0,
            "The fixtures did not exercise pending owners, both sign sources, native sign cameras and the surveyed direction.");
        Console.WriteLine($"Native projection: {comparedEdges} ready edges, {mapEvents} map sign events, " +
            $"{locatorEvents} PPD events, {awaited} initially pending components, {stillPending} pending after neighbor loads.");
        Console.WriteLine($"Active camera hookups on native signs: {signCameras.Count}.");
        Console.WriteLine($"Window projection digest: {Convert.ToHexString(hash.GetHashAndReset())}.");
    }

    private static void VerifyNativeSpeedSign(GameDataManager data)
    {
        const ulong component = 0x241CADB809850001;
        const string passageId = "prefab:241CADB809850001:1:0";
        const string signId = "ppd:241CADB809850001:0";
        var center = new Vector3(43041.51f, 3.73f, -48405.28f);
        var coverage = MapScanCoverage.Create(center, 1100, null, null, 0);
        var snapshot = new NearbyCameraScanner(data).ReadNearby(center, 1100, coverage: coverage);
        var passage = snapshot.PrefabPaths.Single(edge => edge.Id == passageId);
        var signs = snapshot.SpeedLimits.SignProjections!;
        Require(signs.Contains(passage) && !snapshot.PendingSignProjections.ContainsKey(component),
            $"Sign projection is not ready for {passageId}.");
        var sign = signs.On(passage).SingleOrDefault(board => board.SignId == signId);
        Require(sign is { Action.SetKph: 50 } && Math.Abs(sign.AlongMeters - 1.7118) < .002,
            $"Expected the 50 km/h locator {signId} at 1.7118 m on {passageId}.");
        Console.WriteLine($"Native speed sign {signId}: 50 km/h at {sign!.AlongMeters:F4} m on {passageId}.");
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

}
