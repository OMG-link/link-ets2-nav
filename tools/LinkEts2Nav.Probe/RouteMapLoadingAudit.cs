using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class RouteMapLoadingAudit
{
    private sealed record ReadRecord(string Phase, int? Frame, SectorReadObservation Observation);
    private sealed record Lookup(MapObjectKind Kind, string Uid);
    private sealed record Failure(string Phase, int? Frame, string Reason, IReadOnlyList<Lookup> Objects);
    private sealed record Result(IReadOnlyList<byte[]> Frames, IReadOnlyList<ReadRecord> Evidence,
        Failure? Failure, int InitialLoadedSectors);

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IncludeFields = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static int Run(Func<GameDataManager> create, Func<GameDataManager> prepareIndexes, RouteCacheRequest cache,
        int count, string output, CancellationToken token, Func<GameDataManager, NavigationSectorIndex>? openIndex = null)
    {
        openIndex ??= data => data.OpenNavigationSectorIndex(token);
        var (seed, routes) = RandomRouteCache.Read(cache.Path, cache.Mount, count, token);
        var inputSha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(routes, RandomRouteCache.Json)));
        Console.WriteLine($"已校验固定输入，正在准备地图索引。共 {routes.Length} 条路线。");
        var preparation = new List<ReadRecord>();
        var reports = new List<object>();
        object? firstDifference = null;
        Failure? preparationFailure = null;
        bool failed = false;
        string phase = "associationIndex";
        try
        {
            using var data = prepareIndexes();
            using var observation = data.ObserveSectorReads(record => preparation.Add(new(phase, null, record)));
            data.PrepareAssociationIndexes(token);
            phase = "uidIndex";
            using var index = openIndex(data);
        }
        catch (Exception error) when (error is not OperationCanceledException || token.IsCancellationRequested)
        {
            failed = true;
            preparationFailure = new(phase, null, error.Message, []);
        }

        if (!failed)
        for (int sample = 0; sample < routes.Length && !token.IsCancellationRequested; sample++)
        {
            var input = routes[sample];
            Console.WriteLine($"样本 {sample + 1}/{count}，全图加载。");
            var full = RunSample(create, input, fullMap: true, openIndex, token);
            if (!token.IsCancellationRequested) Console.WriteLine($"样本 {sample + 1}/{count}，逐路线加载。");
            var partial = token.IsCancellationRequested
                ? new Result([], [], new("cancelled", null, "The replay was stopped before this attempt.", []), 0)
                : RunSample(create, input, fullMap: false, openIndex, token);
            var divergence = RouteReplayComparison.FirstDifference(input, ReadFrames(full), ReadFrames(partial));
            failed |= divergence is not null || full.Failure is not null || partial.Failure is not null;
            if (firstDifference is null && divergence is not null)
                firstDifference = new { sampleNumber = sample + 1, divergence };

            var fullReads = ReadSectors(full.Evidence);
            var partialReads = ReadSectors(partial.Evidence);
            reports.Add(new
            {
                sampleNumber = sample + 1, input.Number, input.Attempt, input.Key,
                equal = divergence is null && full.Failure is null && partial.Failure is null,
                firstDifference = divergence, fullMap = Summarize(full), perRoute = Summarize(partial),
                sectorsAvoided = fullReads.Except(partialReads).ToArray(),
                additionalPerRouteSectors = partialReads.Except(fullReads).ToArray()
            });
        }

        failed |= token.IsCancellationRequested;
        var report = new
        {
            schema = 1, seed, inputSha256, map = new { cache.Mount.GameBuild, cache.Mount.MapPath, cache.Mount.Sha256,
                cache.Mount.Archives, cache.Mount.Mods },
            requested = count, cancelled = token.IsCancellationRequested, indexCondition = "warm", indexPreparation = preparation,
            indexPreparationFailure = preparationFailure, positionToleranceMeters = RouteReplayComparison.PositionToleranceMeters,
            firstDifference, routes = reports, passed = !failed
        };
        WriteReport(output, report);
        Console.WriteLine($"已写入对照报告：{output}");
        return failed ? 1 : 0;
    }

    private static Result RunSample(Func<GameDataManager> create, RandomRouteInput input, bool fullMap,
        Func<GameDataManager, NavigationSectorIndex> openIndex, CancellationToken token)
    {
        var readings = new List<ReadRecord>();
        var frames = new List<byte[]>();
        string phase = "openDataset";
        int? frameNumber = null;
        var currentObjects = Array.Empty<MapObjectKey>();
        int initial = -1;
        try
        {
            using var data = create();
            using var observation = data.ObserveSectorReads(record =>
                readings.Add(new(record.Source is "associationIndex" or "uidIndex" ? record.Source : phase, frameNumber, record)));
            initial = data.Map.Sectors.Count;
            if (initial != 0) throw new InvalidOperationException("Replay comparison requires an empty dataset per attempt.");
            var scanner = new MapWindowScanner(data);
            phase = "associationIndex";
            data.PrepareAssociationIndexes(token);
            phase = "uidIndex";
            using var index = openIndex(data);
            phase = "preload";

            var local = fullMap ? null : new RoutePreload(input, scanner, index, token);
            NearbyMapSnapshot map;
            RouteJourneyEstimator estimator;
            if (local is null)
            {
                var sectors = data.GetFiles(data.MapPath[..^4]).Where(path => Path.GetExtension(path) == ".base")
                    .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().ToArray();
                if (sectors.Length == 0) throw new InvalidDataException("No mounted map sectors were found.");
                (map, estimator) = RandomRouteAudit.ReadMap(scanner, sectors, token);
                if (map.EmptySectors.Count != 0)
                    throw new InvalidDataException("Mounted sectors not read: " + string.Join(", ", map.EmptySectors));
            }
            else
            {
                map = local.Read();
                var sdk = RouteSnapshot.Parse(input.Nodes, input.Frames[0].Time);
                while (true)
                {
                    using var paths = new RoadPathSource(map, retry: false, confirmInOrder: true);
                    paths.GetRouteComponents(sdk, 0);
                    var required = paths.MapIssues.OfType<MissingMapObjects>().Concat(local.ProjectionDependencies(map))
                        .SelectMany(issue => issue.Keys).Distinct().ToArray();
                    if (required.Length == 0) break;
                    currentObjects = required;
                    var updated = local.Complete(map, required);
                    if (ReferenceEquals(updated, map)) break;
                    map = updated;
                    currentObjects = [];
                }
                estimator = new(data.Map, data.RoadCategoryLimit, JourneyEstimationCalibration.PrefabDistanceFactor,
                    map.Ferries, (prefab, from, to) => data.GetPrefabPassageLengths(prefab.Uid, from, to));
            }
            currentObjects = [];
            double scale = map.Map.NormalScale;
            if (!double.IsFinite(scale) || scale <= 0) throw new InvalidDataException("Invalid world-to-SDK distance scale.");

            phase = "replay";
            RandomRouteAudit.FrameEvidence? evidence = null;
            GuidanceSourcePlan? plan = null;
            var diagnostics = new RandomRouteAudit.ReplayDiagnostics(value => evidence = value, (snapshot, required) =>
            {
                phase = "dependency";
                var context = new MapRetryContext(snapshot, 0);
                currentObjects = required.Where(key => !context.Contains(key)).ToArray();
                if (local is null && currentObjects.Length != 0)
                    throw MissingObjects(currentObjects);
                var updated = local?.Complete(snapshot, currentObjects) ?? snapshot;
                currentObjects = [];
                phase = "replay";
                return updated;
            });
            foreach (var (navigation, _, frame) in RandomRouteAudit.Replay(input, map, estimator, scale, [], [], [],
                sampleStates: false, observeFrame: _ => frameNumber = (frameNumber ?? 0) + 1, token,
                observePlan: timeline => plan = timeline.Sources.SingleOrDefault(source => source.Source == "navigation"),
                diagnostics: diagnostics))
                frames.Add(JsonSerializer.SerializeToUtf8Bytes(RouteReplayObservations.Read(navigation, evidence!, plan, frame)));
            return new(frames, readings, null, initial);
        }
        catch (Exception error) when (error is not OperationCanceledException || token.IsCancellationRequested)
        {
            return new(frames, readings, new(phase, frameNumber, error.Message, currentObjects.Select(key => new Lookup(key.Kind, key.Uid.ToString("X16"))).ToArray()), initial);
        }
    }

    private static bool IsReplayRead(ReadRecord record)
        => record.Phase is "preload" or "dependency" && record.Observation.Source is "window" or "limitRegions"
            && record.Observation.Kind == SectorReadKind.Read;

    private static SectorCoordinate[] ReadSectors(IEnumerable<ReadRecord> evidence)
        => evidence.Where(IsReplayRead)
            .Select(item => item.Observation.Sector).Distinct().OrderBy(sector => sector.X).ThenBy(sector => sector.Z).ToArray();

    private static object Summarize(Result result) => new
    {
        completedFrames = result.Frames.Count, result.InitialLoadedSectors, result.Failure,
        frameDigest = FrameDigest(result.Frames),
        sectors = ReadSectors(result.Evidence),
        readAttempts = result.Evidence.Count(IsReplayRead),
        counts = result.Evidence.GroupBy(item => (item.Phase, item.Observation.Source, item.Observation.Sector))
            .Select(group => new { group.Key.Phase, group.Key.Source, group.Key.Sector,
                requests = group.Count(item => item.Observation.Kind == SectorReadKind.Requested),
                reads = group.Count(item => item.Observation.Kind == SectorReadKind.Read),
                empty = group.Count(item => item.Observation.Kind == SectorReadKind.Empty),
                hits = group.Count(item => item.Observation.Kind == SectorReadKind.MemoryHit),
                failures = group.Select(item => item.Observation.Failure).OfType<string>().ToArray() }),
        evidence = result.Evidence
    };

    private static IEnumerable<RouteReplayComparison.Frame> ReadFrames(Result result)
        => result.Frames.Select(bytes => JsonSerializer.Deserialize<RouteReplayComparison.Frame>(bytes)!);

    private static string FrameDigest(IEnumerable<byte[]> frames)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var frame in frames) hash.AppendData(frame);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void WriteReport(string path, object report)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew))
                JsonSerializer.Serialize(stream, report, ReportJson);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static InvalidDataException MissingObjects(IEnumerable<MapObjectKey> missing)
        => new("Missing native objects after sector lookup: " +
            string.Join(", ", missing.Select(key => $"{key.Kind} {key.Uid:X16}")));

    private sealed class RoutePreload
    {
        private readonly MapWindowScanner scanner;
        private readonly NavigationSectorIndex index;
        private readonly CancellationToken token;
        private readonly HashSet<SectorCoordinate> sectors = [];
        private readonly Vector3[] positions;
        private readonly HashSet<ulong> owners;

        internal RoutePreload(RandomRouteInput input, MapWindowScanner scanner, NavigationSectorIndex index, CancellationToken token)
        {
            this.scanner = scanner;
            this.index = index;
            this.token = token;
            var framePositions = input.Frames.Select(frame => new Vector3((float)frame.X, (float)frame.Y, (float)frame.Z)).ToArray();
            positions = framePositions.Distinct().ToArray();
            owners = input.Steps.Where(step => step.Transport is null).Select(step => step.Owner).ToHashSet();
            foreach (var position in positions)
                sectors.UnionWith(MapScanCoverage.Create(position, 1100, null, null, 0).Sectors);
            for (int i = 1; i < framePositions.Length; i++)
            {
                var a = input.Frames[i - 1];
                var b = input.Frames[i];
                if (input.Steps.Skip(a.Visit).Take(b.Visit - a.Visit + 1).Any(step => step.Transport is not null))
                    continue;
                var (from, to) = (framePositions[i - 1], framePositions[i]);
                int subdivisions = Math.Max(1, (int)Math.Ceiling(Vector3.Distance(from, to) / 100));
                for (int j = 1; j < subdivisions; j++)
                    sectors.UnionWith(MapWindowScanner.SectorsNear(Vector3.Lerp(from, to, (float)j / subdivisions), 200));
            }

            var nodes = input.Nodes.Select(node => node.Uid).Concat(input.Steps.SelectMany(step => new[] { step.From, step.To }));
            foreach (ulong uid in nodes.Distinct())
            {
                token.ThrowIfCancellationRequested();
                if (index.TryGetNode(uid, out var node))
                {
                    sectors.Add(node.Sector);
                    AddItem(node.BackwardItemUid);
                    AddItem(node.ForwardItemUid);
                }
                else AddItem(uid);
            }
            foreach (ulong owner in owners) AddItem(owner);
        }

        private void AddItem(ulong uid)
        {
            if (uid != 0 && index.TryGetItem(uid, out var sector)) sectors.Add(sector);
        }

        internal NearbyMapSnapshot Read()
        {
            var selected = sectors.OrderBy(sector => sector.X).ThenBy(sector => sector.Z).ToArray();
            NearbyMapSnapshot Observe(Vector3 position)
                => scanner.ReadNearby(position, 1100, token, MapScanCoverage.FromRecordedSectors(position, selected));

            var map = Observe(positions[0]);
            var cameras = map.Cameras.DistinctBy(camera => camera.Id, StringComparer.Ordinal)
                .ToDictionary(camera => camera.Id, StringComparer.Ordinal);
            var diagnostics = map.Diagnostics.ToHashSet(StringComparer.Ordinal);
            // The scanner reuses the loaded window for the other recorded poses.
            foreach (var position in positions.Skip(1))
            {
                var next = Observe(position);
                foreach (var camera in next.Cameras) cameras.TryAdd(camera.Id, camera);
                diagnostics.UnionWith(next.Diagnostics);
            }
            return map with { Ferries = FerryJourneyIndex.Load(scanner.Data, token),
                Cameras = cameras.Values.ToArray(), Diagnostics = diagnostics.ToArray() };
        }

        internal IEnumerable<MissingMapObjects> ProjectionDependencies(NearbyMapSnapshot map)
            => map.PendingSignProjections.Where(pair => owners.Contains(pair.Key)).Select(pair => pair.Value)
                .Concat(map.CameraProjections?.Pending.Where(pair => owners.Contains(pair.Key)).Select(pair => pair.Value) ?? []);

        internal NearbyMapSnapshot Complete(NearbyMapSnapshot map, IReadOnlyList<MapObjectKey> keys)
        {
            var context = new MapRetryContext(map, 0);
            var missing = keys.Where(key => !context.Contains(key)).ToArray();
            if (missing.Length == 0) return map;
            int before = sectors.Count;
            foreach (var key in missing)
            {
                if (key.Kind is MapObjectKind.Node or MapObjectKind.PublishedNode)
                {
                    if (index.TryGetNode(key.Uid, out var node)) sectors.Add(node.Sector);
                }
                else AddItem(key.Uid);
            }
            if (before != sectors.Count)
            {
                var updated = Read();
                context = new(updated, 0);
                missing = missing.Where(key => !context.Contains(key)).ToArray();
                if (missing.Length == 0) return updated;
            }
            throw MissingObjects(missing);
        }
    }
}
