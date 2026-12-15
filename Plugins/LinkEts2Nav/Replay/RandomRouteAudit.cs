using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Runtime;

internal static class RandomRouteAudit
{
    private const double SpeedMetersPerSecond = 12;
    private static readonly double[] VisitFractions = [.2, .5, .8];
    internal sealed record Mount(string GameVersion, string[] Archives, string[] Mods);

    private sealed record RouteReport(RandomRouteInput Input, string? GoalCompanyName, List<RouteReplayStep> Traversed,
        List<object> Played, List<object> TransportArrivals)
    {
        internal bool Completed { get; set; }
        internal IReadOnlyList<object>? StationStartArrivals { get; set; }

        internal object Snapshot() => new
        {
            attempt = Input.Attempt, nodes = Input.Key, startUid = Input.Nodes[0].Uid.ToString("X16"), goalUid = Input.Nodes[^1].Uid.ToString("X16"),
            startCompany = Input.StartCompany, goalCompany = Input.GoalCompany, goalCompanyName = GoalCompanyName,
            meters = Input.Steps.Sum(step => step.Meters), sampledSteps = Input.Steps.Select(Witness), steps = Traversed.Select(Witness),
            reroutes = Array.Empty<object>(), played = Played, transportArrivals = TransportArrivals,
            stationStartArrivals = StationStartArrivals,
            replayStatus = Completed ? "completed" : "failed"
        };
    }

    public static int Run(MapWindowScanner scanner, Mount? mount, int count, int seed, string? output,
        Func<IReadOnlyList<SpeechUtterance>, int>? sampleSpeech = null, CancellationToken token = default,
        Action<string>? log = null, RouteCacheRequest? cache = null, bool verifyStationStart = false)
    {
        Action<string> progress = log ?? Console.WriteLine;

        RandomRouteSampler? sampler = null;
        int loadedSectors = 0;
        var failures = new List<object>();
        var unmatched = new List<object>();
        var unmatchedSamples = new List<object>();
        var unplanned = new List<object>();
        var speechRoutes = new List<RouteReport>();
        long frames = 0, transportFrames = 0, matchedFrames = 0;
        if (cache is not null && (sampleSpeech is not null || output is null ||
            string.Equals(Path.GetFullPath(cache.Path), Path.GetFullPath(output),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new ArgumentException("路线缓存和检查报告必须使用不同路径，且缓存仅用于路线检查。");
        RandomRouteInput[]? cached = null;
        if (cache is { Read: true }) (seed, cached) = RandomRouteCache.Read(cache.Path, cache.Mount, count, token);
        var random = new Random(seed);
        int finished = 0, matchedRoutes = 0, routesWithPrefabs = 0, prefabStarts = 0, prefabSeams = 0;
        string stage = "map scan";
        IReadOnlyList<string> mapTransportIssues = [];
        try
        {
            scanner.Data.PrepareAssociationIndexes(token, log ?? Console.Error.WriteLine);
            var data = scanner.Data;
            var sectors = data.GetFiles(data.MapPath[..^4])
                .Where(path => Path.GetExtension(path) == ".base")
                .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(sector => sector.X)
                .ThenBy(sector => sector.Z).ToArray();
            if (sectors.Length == 0) throw new InvalidDataException("No mounted map sectors were found.");
            progress($"Loading navigation for {sectors.Length} mounted map sectors.");
            var (map, estimator) = ReadMap(scanner, sectors, token);
            loadedSectors = map.Map.Sectors.Count;
            mapTransportIssues = map.Ferries?.ConnectionIssues ?? [];
            if (sectors.Except(map.Map.Sectors.Keys).Any()) throw new InvalidDataException("The mounted map contains unread sectors.");
            double sdkScale = map.Map.NormalScale;
            if (!double.IsFinite(sdkScale) || sdkScale <= 0) throw new InvalidDataException("Invalid world-to-SDK distance scale.");
            stage = "route generation";
            if (cached is null)
            {
                sampler = new RandomRouteSampler(map, data, token);
                progress($"Endpoint inventory: {sampler.CompanyNodes} company and {sampler.OrdinaryNodes} ordinary nodes.");
                foreach (string issue in sampler.TransportIssues) progress("Transport connection omitted: " + issue);
            }
            RandomRouteInput Draw(int number)
            {
                var sampled = sampler!.Next(random, token);
                return BuildInput(sampled, number, sampler.Draws.Draws, sampler.IsCompany(sampled.Start),
                    sampler.IsCompany(sampled.Goal), map, sdkScale, token);
            }
            if (cache is { Read: false })
            {
                cached = Enumerable.Range(1, count).Select(Draw).ToArray();
                RandomRouteCache.Write(cache.Path, cache.Mount, seed, cached, token);
            }
            for (int index = 0; index < count; index++)
            {
                var input = cached?[index] ?? Draw(index + 1);
                progress($"Route {index + 1}/{count}: {input.Nodes[0].Uid:X16} -> {input.Nodes[^1].Uid:X16}.");
                long attempts = input.Attempt;
                var walk = input.Steps;
                string key = input.Key;
                if (walk.Any(step => step.Type == "prefab")) routesWithPrefabs++;
                prefabSeams += walk.Zip(walk.Skip(1)).Count(pair => pair.First.Type == "prefab" && pair.Second.Type == "prefab");
                if (walk[0].Type == "prefab") prefabStarts++;
                int samples = 0;
                var missingFractions = new Dictionary<int, List<double>>();
                bool matched = false;
                bool planned = false;
                string? lastState = null;
                var played = new List<object>();
                var traversed = new List<RouteReplayStep>();
                var arrivals = new List<object>();
                RouteReplayFrame? lastFrame = null;
                RouteReport? routeReport = null;
                if (output is not null)
                {
                    routeReport = new(input, map.Companies.AtTerminal(input.Nodes[^1].Uid)?.DisplayName, traversed, played, arrivals);
                    speechRoutes.Add(routeReport);
                }
                var cues = new List<SpeechUtterance>();
                try
                {
                    foreach (var (nav, hasStructure, frame) in Replay(input, map, estimator, sdkScale, played, cues,
                        arrivals, sampleSpeech is not null, frame => lastFrame = frame, token))
                    {
                        samples++;
                        int visit = frame.Visit;
                        if (visit == traversed.Count) traversed.Add(walk[visit]);
                        if (walk[visit].Transport is not null) { transportFrames++; continue; }
                        frames++;
                        planned |= hasStructure;
                        lastState = nav.State;
                        if (nav.ConfirmedAheadMeters.HasValue) { matchedFrames++; matched = true; }
                        else
                        {
                            if (!missingFractions.TryGetValue(visit, out var fractions))
                            {
                                fractions = [];
                                missingFractions.Add(visit, fractions);
                            }
                            fractions.Add(frame.Fraction);
                        }
                    }
                    if (matched) matchedRoutes++;
                    else unmatched.Add(new { attempt = attempts, nodes = key, state = lastState, steps = walk.Select(Witness) });
                    if (!planned) unplanned.Add(new { attempt = attempts, nodes = key, steps = walk.Select(Witness) });
                    if (verifyStationStart && walk.Any(step => step.Transport is not null))
                    {
                        progress($"Route {index + 1}/{count}: confirmed {arrivals.Count} arrivals; replaying from the departure station without SDK transport events.");
                        var fromStation = FromFirstStation(input);
                        var stationArrivals = new List<object>();
                        var stationCues = new List<SpeechUtterance>();
                        var last = Replay(fromStation,map,estimator,sdkScale,[],stationCues,stationArrivals,false,
                            frame=>lastFrame=frame,token).Last();
                        if (last.Frame != input.Frames[^1] || !stationArrivals.SequenceEqual(arrivals)
                            || !stationCues.Any(cue=>cue.Text.EndsWith("导航结束。",StringComparison.Ordinal)))
                            throw new InvalidDataException("Replay from the departure station did not confirm the same arrivals and finish the original journey.");
                        if (routeReport is not null) routeReport.StationStartArrivals = stationArrivals;
                    }
                    if (routeReport is not null) routeReport.Completed = true;
                    finished++;
                }
                catch (Exception error) when (output is not null && error is not OperationCanceledException)
                {
                    int visit = lastFrame?.Visit ?? 0;
                    failures.Add(new { stage = "navigation", attempt = attempts, visit, sample = samples,
                        nodes = key, position = lastFrame is null ? null : new { lastFrame.X, lastFrame.Y, lastFrame.Z },
                        step = Witness(walk[visit]), error = error.ToString() });
                    if (sampleSpeech is not null) break;
                    continue;
                }
                if (sampleSpeech is not null)
                {
                    stage = "speech budget planning";
                    count = sampleSpeech(cues);
                    stage = "route generation";
                }
                if (missingFractions.Count > 0)
                    unmatchedSamples.Add(new { attempt = attempts, nodes = key, visits = missingFractions.Select(p => new {
                        visit = p.Key, from = traversed[p.Key].From.ToString("X16"), to = traversed[p.Key].To.ToString("X16"),
                        fractions = p.Value, step = Witness(traversed[p.Key])
                    }).ToArray() });
            }
        }
        catch (Exception error) when (output is not null && error is not OperationCanceledException)
        {
            failures.Add(new { stage, error = error.ToString() });
        }

        if (output is not null)
        {
            var draws = sampler?.Draws ?? new(0, 0, 0, 0, 0, 0);
            var report = new { GameVersion = mount?.GameVersion, Archives = mount?.Archives, Mods = mount?.Mods, loadedSectors, seed, requested = count,
                attempts = sampler is null ? cached?.LastOrDefault()?.Attempt ?? 0 : draws.Draws,
                routeInputs = cache is { Read: true } ? "cache" : "sampled",
                transportIssues = sampler?.TransportIssues ?? mapTransportIssues, endpointCandidates = new { company = sampler?.CompanyNodes ?? 0, ordinary = sampler?.OrdinaryNodes ?? 0 },
                endpointDraws = draws, generated = speechRoutes.Count, finished, plannedRoutes = finished - unplanned.Count, matchedRoutes, routesWithPrefabs,
                prefabStarts, prefabSeams, frames, transportFrames, matchedFrames, audioMode = "silent-sampling",
                journeyEstimate = sampleSpeech is null ? "navigation-map" : "simulated-physical-route",
                failures, unplanned, unmatched, unmatchedSamples, speechRoutes = speechRoutes.Select(route => route.Snapshot()) };
            var path = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew))
                    JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
            Console.WriteLine($"Seed {seed}: generated {speechRoutes.Count}/{count}, finished {finished}, unplanned {unplanned.Count}, matched {matchedRoutes}, failures {failures.Count}. {path}");
        }
        if (finished != count || failures.Count != 0 || unplanned.Count != 0) return 1;
        return unmatched.Count == 0 ? 0 : 2;
    }

    internal static (NearbyMapSnapshot Map, RouteJourneyEstimator Estimator) ReadMap(MapWindowScanner scanner,
        IReadOnlyList<SectorCoordinate> sectors, CancellationToken token)
    {
        var data = scanner.Data;
        var map = scanner.ReadNearby(Vector3.Zero, cancellationToken: token, coverage: MapScanCoverage.EntireMap(sectors));
        // An offline archive mount has no host route cache to publish the station index.
        var ferries = map.Ferries ?? FerryJourneyIndex.Load(data, token);
        var estimator = scanner.JourneyEstimator ?? new RouteJourneyEstimator(data.Map, data.RoadCategoryLimit,
            JourneyEstimationCalibration.PrefabDistanceFactor, ferries, (prefab, from, to) => data.GetPrefabPassageLengths(prefab.Uid, from, to));
        return (map with { Ferries = ferries }, estimator);
    }

    internal sealed record FrameEvidence(NavigationRouteState Route, RouteReferenceProjection? Projection,
        IReadOnlyList<QueuedGuidanceSpeech> Queued, IReadOnlyList<GuidancePlaybackReceipt> Played);

    internal sealed record ReplayDiagnostics(Action<FrameEvidence> Observe,
        Func<NearbyMapSnapshot, IReadOnlyList<MapObjectKey>, NearbyMapSnapshot> CompleteDependencies);

    internal static IEnumerable<(NavigationDiagnostic Navigation, bool HasStructure, RouteReplayFrame Frame)> Replay(
        RandomRouteInput input, NearbyMapSnapshot map, RouteJourneyEstimator estimator, double sdkScale, List<object> played,
        List<SpeechUtterance> cues, List<object> arrivals, bool sampleStates, Action<RouteReplayFrame> observeFrame, CancellationToken token,
        Action<string>? navigationLog = null, Func<PlaceSpeechValue, bool>? canSpeakName = null,
        Action<GuidanceTimeline>? observePlan = null, ReplayDiagnostics? diagnostics = null)
    {
        var nodes = input.Nodes;
        RouteReplayFrame? current = null;
        var queued = new List<QueuedGuidanceSpeech>();
        var receipts = new List<GuidancePlaybackReceipt>();
        bool usesTransport = input.Steps.Any(step => step.Transport is not null);
        bool hasTransportSignals = input.Frames.Any(frame => frame.Signal is not null);
        using var speech = new AuditSpeechPlayback((cue, receipt) =>
        {
            if (diagnostics is not null) receipts.Add(receipt);
            cues.Add(receipt.Original);
            played.Add(new { visit = current!.Visit, fraction = current.Fraction,
                x = current.X, z = current.Z, source = cue.Source, stage = cue.Stage, eventId = cue.EventId,
                triggerId = cue.TriggerId, text = receipt.Original.Text, content = receipt.Original.Content,
                spokenText = receipt.SpokenText, audioSource = receipt.AudioSource?.ToString(),
                origin = receipt.Origin.ToString(), unavailableReason = receipt.UnavailableReason?.ToString() });
        });
        var guidance = speech.Guidance;
        MapRetryCoordinator? retries = diagnostics is null ? null : new();
        var requests = retries is null ? null : new ReplayMapRequests(retries);
        var signWaits = retries is null ? null : new SignProjectionWaits(retries);
        var cameraWaits = retries is null ? null : new CameraProjectionWaits(retries);
        long mapRevision = 0;
        if (retries is not null)
        {
            guidance.Queued += queued.Add;
            map = Adopt(map);
        }

        NearbyMapSnapshot Adopt(NearbyMapSnapshot snapshot)
        {
            snapshot = snapshot with { Retries = requests };
            signWaits!.BeforeAdopt(snapshot);
            cameraWaits!.BeforeAdopt(snapshot);
            retries!.Adopt(snapshot, ++mapRevision);
            var projected = signWaits.AfterAdopt(snapshot);
            cameraWaits.AfterAdopt(projected);
            return projected;
        }

        guidance.JourneyEstimateProvider = stableRoute =>
        {
            if (!sampleStates) return estimator.Estimate(stableRoute);
            double driving = current!.Remaining / sdkScale;
            double transportTime = 0;
            foreach (var step in input.Steps.Skip(current.Visit + (current.Arrival ? 1 : 0)).Where(step => step.Transport is not null))
            {
                // The chord is a routing cost. The journey estimate charges time but no driven distance.
                driving -= step.Meters;
                transportTime += RouteJourneyEstimator.TransportSeconds;
            }
            driving = Math.Max(0, driving);
            return new(driving, driving / SpeedMetersPerSecond + transportTime, null);
        };
        using var runtime = new NavigationRuntime(guidance: guidance, log: navigationLog, canSpeakName: canSpeakName);
        var signals = new TrafficLightReminderRuntime(guidance, new());
        var store = new GameSnapshotStore();
        if (map.Ferries is {} stations) store.SetTransportStations(stations);
        var host = new NavigationHostSession(guidance, runtime, signals, store);
        var tracker = NavigationRouteState.Empty;
        var binder = new TrafficSignalBinder();
        var stoppedAt = new HashSet<string>(StringComparer.Ordinal);
        TrafficSignalObservation[] lamps = sampleStates
            ? input.Steps.Where(step => step.Curves is not null).SelectMany(step =>
                step.Curves!.Select(curve => map.TrafficSignals.Find(step.Owner, curve)))
                .OfType<TrafficSignalControl>().Where(control => (control.Kind & TrafficSignalKind.TrafficLight) != 0)
                .SelectMany(control => control.Lamps).Distinct()
                .Select((lamp, index) => new TrafficSignalObservation(index, lamp.Position, lamp.Rotation, SignalPhase.Red, 2)).ToArray()
            : [];
        if (lamps.Length != 0) speech.PrepareCue(TrafficLightReminderRuntime.Cue);
        double dwell = 0;
        try
        {
            foreach (var frame in input.Frames)
            {
                token.ThrowIfCancellationRequested();
                queued.Clear();
                receipts.Clear();
                current = frame;
                observeFrame(frame);
                var now = frame.Time.AddSeconds(dwell);
                var route = RouteSnapshot.Parse(nodes.Skip(frame.Start).Take(frame.Count), now);
                var vehicle = frame.Vehicle() with { ReceivedAt = now, SimulationTime = (ulong)(now - DateTimeOffset.UnixEpoch).Ticks / 10 };
                GameDataSnapshot data;
                if (usesTransport)
                {
                    var signal = frame.Signal;
                    FerryTelemetrySample? raw = signal is null ? null : new(signal.Flag, signal.Source, signal.Target, 0);
                    var baseline = hasTransportSignals && frame == input.Frames[0] ? new FerryTelemetrySample(false, "", "", 0) : null;
                    store.UpdateVehicle(vehicle, signal?.Kind == TransportKind.Ferry ? raw : baseline,
                        signal?.Kind == TransportKind.Train ? raw : baseline);
                    store.UpdateRoute(route);
                    data = store.Capture(now);
                    if (frame.Arrival)
                    {
                        var leg = input.Steps[frame.Visit].Transport!;
                        if (data.FerryArrival is not {} arrival || arrival.CurrentSessionId != data.SessionId
                            || arrival.ObservedAt != now || arrival.Kind != leg.Kind || arrival.SourceId != leg.Source || arrival.TargetId != leg.Target)
                        {
                            throw new InvalidDataException($"{leg.Kind} {leg.Source} -> {leg.Target}: arrival was not confirmed at ({frame.X:R}, {frame.Y:R}, {frame.Z:R}).");
                        }
                        arrivals.Add(new { kind = leg.Kind.ToString().ToLowerInvariant(), leg.Source, leg.Target, frame.Visit, frame.X, frame.Y, frame.Z });
                    }
                    host.Observe(data, now, null);
                }
                else
                {
                    tracker = tracker.Accept(route);
                    data = new(vehicle, route, route.Availability, "route-audit", true) { NavigationRoute = tracker };
                    guidance.Observe(data, now);
                }
                speech.FinishBatch();
                var nav = runtime.ProcessFrame(data, map, now).Navigation!;
                observePlan?.Invoke(guidance.Timeline);
                signals.Process(data, map, nav, guidance.CurrentRoute, now);
                guidance.Tick(data, now);
                speech.FinishBatch();
                if (lamps.Length != 0 && frame.Signal is null && !frame.Arrival
                    && binder.Match(data with { TrafficSignals = new(now, lamps) }, map, nav, guidance.CurrentRoute.Availability, out _) is {} stop
                    && stoppedAt.Add(stop.Control.Id))
                {
                    for (int tenth = 1; tenth <= 15; tenth++)
                    {
                        var waiting = now.AddSeconds(tenth / 10d);
                        var stopped = data with
                        {
                            Vehicle = vehicle with { ReceivedAt = waiting, SpeedMetersPerSecond = 0 },
                            TrafficSignals = new(waiting, lamps.Select(lamp => lamp with { PhaseRemaining = 2 - tenth / 10f }).ToArray())
                        };
                        guidance.Observe(stopped, waiting);
                        signals.Process(stopped, map, nav, guidance.CurrentRoute, waiting);
                        guidance.Tick(stopped, waiting);
                        speech.FinishBatch();
                    }
                    dwell += 1.5;
                }
                if (sampleStates && input.Number % 20 == 1 && frame == input.Frames[0])
                {
                    var positionSignal = new PositionSignalTracker();
                    positionSignal.Update(null, vehicle);
                    dwell += 5.1;
                    var stale = frame.Time.AddSeconds(dwell);
                    var weak = data with { IsVehicleUsable = false, PositionSignal = positionSignal.Capture(stale) };
                    guidance.Observe(weak, stale);
                    guidance.Tick(weak, stale);
                    speech.FinishBatch();
                }
                if (diagnostics is not null)
                {
                    diagnostics.Observe(new(guidance.RouteFor(data), runtime.ReferenceProjection, queued.ToArray(), receipts.ToArray()));
                    while (requests!.Take() is { Length: > 0 } keys)
                    {
                        var updated = diagnostics.CompleteDependencies(map, keys);
                        if (ReferenceEquals(map, updated)) break;
                        map = Adopt(updated);
                        if (map.Ferries is { } updatedStations) store.SetTransportStations(updatedStations);
                    }
                }
                yield return (nav, runtime.StructureBuildCount > 0, frame);
            }
        }
        finally
        {
            runtime.Reset();
            signals.Reset();
            binder.Reset();
        }
    }

    // Navigation asks through its normal scheduler. Replay drives the requested reads between input frames.
    private sealed class ReplayMapRequests(MapRetryCoordinator coordinator) : IMapRetryScheduler
    {
        private readonly HashSet<MapObjectKey> requested = [];
        public long ScopeVersion => coordinator.ScopeVersion;

        internal MapObjectKey[] Take()
        {
            var keys = requested.ToArray();
            requested.Clear();
            return keys;
        }

        public MapQueryOperation<T> Query<T>(string key, Func<MapRetryContext, MapQueryResult<T>> query,
            CancellationToken cancellationToken = default)
        {
            var operation = coordinator.Query(key, context => Record(query(context)), cancellationToken);
            return operation with { Result = Record(operation.Result) };
        }

        public MapRetryHandle<T> WaitFor<T>(string key, MissingMapObjects missing, T localValue,
            Func<MapRetryContext, MapQueryResult<T>> query)
        {
            requested.UnionWith(missing.Keys);
            return coordinator.WaitFor(key, missing, localValue, context => Record(query(context)));
        }

        private MapQueryResult<T> Record<T>(MapQueryResult<T> result)
        {
            if (result.Issue is MissingMapObjects missing) requested.UnionWith(missing.Keys);
            return result;
        }
    }

    internal static RandomRouteInput FromFirstStation(RandomRouteInput input)
    {
        var frames=input.Frames.SkipWhile(frame=>frame.Signal is null).Select(frame=>frame with{Signal=null}).ToArray();
        if(frames.Length==0)throw new InvalidDataException("No departure station frame in transport replay.");
        return input with{Frames=frames};
    }

    private static object Witness(RouteReplayStep step) => new
    {
        owner = step.Owner.ToString("X16"), from = step.From.ToString("X16"), to = step.To.ToString("X16"), type = step.Type,
        entry = step.Entry, exit = step.Exit, inputs = step.Inputs, outputs = step.Outputs,
        step.Meters, curves = step.Curves, forward = step.Forward, nativeEntry = step.NativeEntry, nativeExit = step.NativeExit,
        transport = step.Transport is {} leg ? new { kind = leg.Kind.ToString().ToLowerInvariant(), leg.Source, leg.Target } : null
    };

    internal static RandomRouteInput BuildInput(RandomRoute route, int number, long attempt, bool startCompany,
        bool goalCompany, NearbyMapSnapshot map, double sdkScale, CancellationToken token)
    {
        var walk = route.Steps;
        var nodes = Nodes(walk, sdkScale);
        var frames = new List<RouteReplayFrame>();
        double elapsed = 0;
        bool ferry = false, train = false;
        for (int visit = 0; visit < walk.Count; visit++)
        {
            token.ThrowIfCancellationRequested();
            var step = walk[visit];
            void Add(double seconds, int start, double fraction, Vector3 position, double heading, double speed,
                double remaining, RouteReplaySignal? signal = null, bool arrival = false)
            {
                long ticks = TimeSpan.FromSeconds(seconds).Ticks;
                if (frames.Count > 0) ticks = Math.Max(ticks, frames[^1].Ticks + 10);
                frames.Add(new(visit, fraction, start, nodes.Length - start, ticks, position.X, position.Y,
                    position.Z, heading, speed, remaining, signal, arrival));
            }
            if (step.Transport is {} leg)
            {
                bool flag = leg.Source.Train ? train = !train : ferry = !ferry;
                var signal = new RouteReplaySignal(leg.Source.Train ? TransportKind.Train : TransportKind.Ferry, flag, leg.Source.Id, leg.Target.Id);
                double heading = frames[^1].Heading;
                // The event flag and its payload must be observed twice before relocation.
                Add(elapsed + .1, visit - 1, 0, leg.Source.Position, heading, 0, nodes[visit].DistanceToEndMeters, signal);
                Add(elapsed + .2, visit - 1, 0, leg.Source.Position, heading, 0, nodes[visit].DistanceToEndMeters, signal);
                elapsed += RouteJourneyEstimator.TransportSeconds;
                var exitPosition = map.Map.Nodes[leg.ExitUid].Position;
                Add(elapsed, visit + 1, 1, leg.Target.UnloadPosition, Heading(exitPosition - leg.Target.UnloadPosition),
                    0, nodes[visit + 1].DistanceToEndMeters, arrival: true);
                continue;
            }

            var roadNavigation=step.Road is {} road
                ?map.Data!.GetRoadNavigation(road)??throw new NavigationContractException($"Replay road {road.Uid:X16} has no navigation geometry.")
                :null;
            var line=roadNavigation is not null?RoadReplayLine(step,roadNavigation)
                :step.Lane is {} lane?new LanePolyline(lane.Points,lane.SegmentStarts):null;
            bool entering = visit + 1 < walk.Count && walk[visit + 1].Transport is not null;
            bool beforeEntry = visit + 2 < walk.Count && walk[visit + 2].Transport is not null;
            // Sample the SDK node on the same road reference used for route progress.
            // A lane offset at the end of a curve can fall outside that reference.
            var entrance=beforeEntry&&roadNavigation is not null
                ?new LanePolyline(roadNavigation.Direction(step.From==roadNavigation.Road.Node.Uid).Points):line;
            bool last = visit == walk.Count - 1;
            var fractions = beforeEntry ? VisitFractions.Append(1)
                : last ? VisitFractions.Append(1 - Math.Min(.1, 1 / step.Meters)) : VisitFractions;
            if (entering)
            {
                fractions = new[] { Math.Min(.2, 1 / Math.Max(1, step.Meters)) }.Concat(fractions).Append(1).Distinct().Order();
                if (visit == 0) fractions = fractions.Prepend(0);
            }
            foreach (double fraction in fractions)
            {
                Vector3 position, direction;
                var geometry=beforeEntry&&fraction==1?entrance:line;
                if(geometry is not null)
                {
                    double station=geometry.Length*fraction;
                    position=geometry.At(station);
                    direction=geometry.Heading(station);
                }
                else
                {
                    var port = step.Station!;
                    bool inbound = step.To == port.NodeUid;
                    var from = inbound ? map.Map.Nodes[step.From].Position : port.UnloadPosition;
                    var to = inbound ? port.Position : map.Map.Nodes[step.To].Position;
                    position = Vector3.Lerp(from, to, (float)fraction);
                    direction = to - from;
                }
                double remaining = nodes[visit].DistanceToEndMeters
                    + (nodes[visit + 1].DistanceToEndMeters - nodes[visit].DistanceToEndMeters) * fraction;
                Add(elapsed + step.Meters * fraction / SpeedMetersPerSecond, visit, fraction, position,
                    Heading(direction), SpeedMetersPerSecond, remaining);
            }
            elapsed += step.Meters / SpeedMetersPerSecond;
        }
        return new(number, attempt, startCompany, goalCompany, nodes, walk.Select(RouteReplayStep.FromStep).ToArray(), frames.ToArray());
    }

    private static double Heading(Vector3 direction) => Math.Atan2(-direction.X, -direction.Z) / Math.Tau;

    private static RouteNode[] Nodes(IReadOnlyList<RandomRouteStep> walk, double sdkScale)
    {
        var nodes = new RouteNode[walk.Count + 1];
        nodes[^1] = new(walk[^1].To, 0, 0);
        double meters = 0, seconds = 0;
        for (int i = walk.Count - 1; i >= 0; i--)
        {
            meters += walk[i].Meters * sdkScale;
            seconds += walk[i].Transport is null ? walk[i].Meters / SpeedMetersPerSecond : RouteJourneyEstimator.TransportSeconds;
            nodes[i] = new(walk[i].From, Math.Max((float)meters, MathF.BitIncrement(nodes[i + 1].DistanceToEndMeters)), (float)seconds);
        }
        return nodes;
    }

    internal static LanePolyline RoadReplayLine(RandomRouteStep step, RoadNavigationData navigation)
    {
        var road = navigation.Road;
        bool forward = step.From == road.Node.Uid;
        var direction = navigation.Direction(forward);
        int slot = navigation.ReferenceLaneSlot(forward) ??
            throw new NavigationContractException($"Replay road {road.Uid:X16}, from {step.From:X16} to {step.To:X16} has no player reference lane.");
        double offset = direction.LaneCenterOffsets[slot] * (forward ? 1 : -1);
        return new LanePolyline(LaneGeometry.Offset(direction.Points, offset));
    }

}
