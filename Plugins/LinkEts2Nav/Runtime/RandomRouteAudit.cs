using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Runtime;

internal static class RandomRouteAudit
{
    private const double SpeedMetersPerSecond = 12;
    private static readonly double[] VisitFractions = [.2, .5, .8];
    internal sealed record Mount(string GameVersion, string[] Archives, string[] Mods);

    private sealed record RouteReport(long Attempt, string Key, RandomRoute Sampled, bool StartCompany,
        bool GoalCompany, string? GoalCompanyName, List<RandomRouteStep> Traversed, List<object> Reroutes, List<object> Played)
    {
        internal bool Completed { get; set; }

        internal object Snapshot() => new
        {
            attempt = Attempt, nodes = Key, startUid = Sampled.Start.ToString("X16"), goalUid = Sampled.Goal.ToString("X16"),
            startCompany = StartCompany, goalCompany = GoalCompany, goalCompanyName = GoalCompanyName,
            meters = Sampled.Meters, sampledSteps = Sampled.Steps.Select(Witness).ToArray(),
            steps = Traversed.Select(step => new { owner = step.Owner.ToString("X16"), from = step.From.ToString("X16"), to = step.To.ToString("X16"),
                type = step.Road is null ? "prefab" : "road", entry = step.Entry, exit = step.Exit, inputs = step.Inputs, outputs = step.Outputs }).ToArray(),
            reroutes = Reroutes, played = Played, replayStatus = Completed ? "completed" : "failed"
        };
    }

    public static int Run(NearbyCameraScanner scanner, Mount? mount, int count, int seed, string? output,
        Func<IReadOnlyList<SpeechUtterance>, int>? sampleSpeech = null, CancellationToken token = default,
        Action<string>? log = null)
    {
        Action<string> progress = log ?? Console.WriteLine;
        var random = new Random(seed);
        RandomRouteSampler? sampler = null;
        int loadedSectors = 0;
        var failures = new List<object>();
        var unmatched = new List<object>();
        var unmatchedSamples = new List<object>();
        var unplanned = new List<object>();
        var speechRoutes = new List<RouteReport>();
        long frames = 0, matchedFrames = 0, completeLaneFrames = 0;
        long attempts = 0;
        int finished = 0, matchedRoutes = 0, routesWithPrefabs = 0, prefabStarts = 0, prefabSeams = 0;
        string stage = "map scan";
        try
        {
            scanner.Data.PrepareSignAssociations(token, log ?? Console.Error.WriteLine);
            var data = scanner.Data;
            var sectors = data.GetFiles(data.MapPath[..^4])
                .Where(path => Path.GetExtension(path) == ".base")
                .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(sector => sector.X)
                .ThenBy(sector => sector.Z).ToArray();
            if (sectors.Length == 0) throw new InvalidDataException("No mounted map sectors were found.");
            progress($"Loading navigation for {sectors.Length} mounted map sectors.");
            var map = scanner.ReadNearby(Vector3.Zero, cancellationToken: token, coverage: MapScanCoverage.EntireMap(sectors));
            loadedSectors = map.Map.Sectors.Count;
            if (sectors.Except(map.Map.Sectors.Keys).Any()) throw new InvalidDataException("The mounted map contains unread sectors.");
            double sdkScale = map.Map.NormalScale;
            if (!double.IsFinite(sdkScale) || sdkScale <= 0) throw new InvalidDataException("Invalid world-to-SDK distance scale.");
            var estimator = scanner.JourneyEstimator ?? new RouteJourneyEstimator(data.Map, data.RoadCategoryLimit,
                JourneyEstimationCalibration.PrefabDistanceFactor, scanner.Ferries, (p,a,b) => data.GetPrefabPassageLengths(p.Uid,a,b));
            stage = "route generation";
            sampler = new RandomRouteSampler(map, data, token);
            progress($"Endpoint inventory: {sampler.CompanyNodes} company and {sampler.OrdinaryNodes} ordinary nodes.");
            while (finished < count)
            {
                var sampled = sampler.Next(random, token);
                attempts = sampler.Draws.Draws;
                var walk = sampled.Steps;
                string key = string.Join('-', walk.Select(step => step.From).Append(sampled.Goal).Select(uid => uid.ToString("X16")));
                if (walk.Any(s => s.Lane is not null)) routesWithPrefabs++;
                prefabSeams += walk.Zip(walk.Skip(1)).Count(pair => pair.First.Lane is not null && pair.Second.Lane is not null);
                if (walk[0].Lane is not null) prefabStarts++;
                int samples = 0;
                var missingFractions = new Dictionary<int, List<double>>();
                bool matched = false;
                bool planned = false;
                string? lastState = null;
                var played = new List<object>();
                var reroutes = new List<object>();
                var traversed = new List<RandomRouteStep>();
                RouteReport? routeReport = null;
                if (output is not null)
                {
                    routeReport = new(attempts, key, sampled, sampler.IsCompany(sampled.Start), sampler.IsCompany(sampled.Goal),
                        map.Companies.AtTerminal(sampled.Goal)?.DisplayName, traversed, reroutes, played);
                    speechRoutes.Add(routeReport);
                }
                var cues = new List<SpeechUtterance>();
                try
                {
                    var nodes = Nodes(walk, sdkScale);
                    foreach (var (nav, hasStructure, step, visit, fraction) in Replay(walk, nodes, sampler, sampled.Goal, map, estimator,
                        sdkScale, played, reroutes, cues, sampleSpeech is not null, finished + 1, token))
                    {
                        samples++;
                        if (visit == traversed.Count) traversed.Add(step);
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
                            fractions.Add(fraction);
                        }
                        if (nav.LaneRoute?.Complete == true) completeLaneFrames++;
                    }
                    if (matched) matchedRoutes++;
                    else unmatched.Add(new { attempt = attempts, nodes = key, state = lastState, steps = walk.Select(Witness) });
                    if (!planned) unplanned.Add(new { attempt = attempts, nodes = key, steps = walk.Select(Witness) });
                    if (routeReport is not null) routeReport.Completed = true;
                    finished++;
                }
                catch (Exception error) when (output is not null && error is not OperationCanceledException)
                {
                    int visit = samples / VisitFractions.Length;
                    failures.Add(new { stage = "navigation", attempt = attempts, visit, sample = samples % VisitFractions.Length,
                        nodes = key, step = visit < walk.Count ? Witness(walk[visit]) : null, error = error.ToString() });
                    break;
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
                attempts = draws.Draws, endpointCandidates = new { company = sampler?.CompanyNodes ?? 0, ordinary = sampler?.OrdinaryNodes ?? 0 },
                endpointDraws = draws, generated = speechRoutes.Count, finished, plannedRoutes = finished - unplanned.Count, matchedRoutes, routesWithPrefabs,
                prefabStarts, prefabSeams, frames, matchedFrames, completeLaneFrames, audioMode = "silent-sampling",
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

    private static IEnumerable<(NavigationDiagnostic Navigation, bool HasStructure, RandomRouteStep Step, int Visit, double Fraction)> Replay(
        IReadOnlyList<RandomRouteStep> walk, RouteNode[] nodes, RandomRouteSampler sampler, ulong goal,
        NearbyMapSnapshot map, RouteJourneyEstimator estimator, double sdkScale, List<object> played, List<object> reroutes,
        List<SpeechUtterance> cues, bool sampleStates, int routeNumber, CancellationToken token)
    {
        var state = NavigationRouteState.Empty;
        int currentVisit = 0;
        double currentFraction = 0, currentX = 0, currentZ = 0;
        using var speech = new AuditSpeechPlayback((cue, receipt) =>
        {
            cues.Add(receipt.Original);
            played.Add(new { visit = currentVisit, fraction = currentFraction,
                x = currentX, z = currentZ, source = cue.Source, stage = cue.Stage, eventId = cue.EventId,
                triggerId = cue.TriggerId, text = receipt.Original.Text, content = receipt.Original.Content,
                spokenText = receipt.SpokenText, audioSource = receipt.AudioSource?.ToString(),
                origin = receipt.Origin.ToString(), unavailableReason = receipt.UnavailableReason?.ToString() });
        });
        var guidance = speech.Guidance;
        double simulatedRemaining = 0;
        // The simulator knows the chosen physical corridors and its driving speed.
        // The journey tracker still decides whether and when a replacement can speak.
        guidance.JourneyEstimateProvider = data => sampleStates
            ? new(simulatedRemaining, simulatedRemaining / SpeedMetersPerSecond, null)
            : estimator.Estimate(data.Route);
        var runtime = new NavigationRuntime(guidance: guidance);
        var signals = new TrafficLightReminderRuntime(guidance, new());
        var binder = new TrafficSignalBinder();
        var stoppedAt = new HashSet<string>(StringComparer.Ordinal);
        TrafficSignalObservation[] lamps = sampleStates
            ? walk.Where(step => step.Lane is not null).SelectMany(step =>
                step.Lane!.CurveIndices.Select(curve => map.TrafficSignals.Find(step.Owner, curve)))
                .OfType<TrafficSignalControl>().Where(control => (control.Kind & TrafficSignalKind.TrafficLight) != 0)
                .SelectMany(control => control.Lamps).Distinct()
                .Select((lamp, index) => new TrafficSignalObservation(index, lamp.Position, lamp.Rotation, SignalPhase.Red, 2)).ToArray()
            : [];
        if (lamps.Length != 0) speech.PrepareCue(TrafficLightReminderRuntime.Cue);
        double dwell = 0;
        double driven = 0;
        try
        {
            for (int visit = 0; visit < walk.Count; visit++)
            {
                var step = walk[visit];
                var roadLane = step.Road is {} road
                    ? RoadReplayLine(step, map.Data!.GetRoadNavigation(road) ??
                        throw new NavigationContractException($"Replay road {road.Uid:X16} has no navigation geometry."))
                    : null;
                var fractions = visit == walk.Count - 1
                    ? VisitFractions.Append(1 - Math.Min(.1, 1 / walk[visit].Meters)) : VisitFractions;
                foreach (double fraction in fractions)
                {
                    token.ThrowIfCancellationRequested();
                    double seconds = (driven + walk[visit].Meters * fraction) / SpeedMetersPerSecond;
                    var now = DateTimeOffset.UnixEpoch.AddSeconds(seconds + dwell);
                    RouteSnapshot? routeBefore = null;
                    long continuityBefore = state.ContinuityGeneration;
                    if (sampleStates && visit == Math.Max(1, walk.Count / 2) && visit + 1 < walk.Count && fraction == .5
                        && sampler.Alternate(walk[visit], goal, walk[visit + 1].To, token) is {} alternative)
                    {
                        routeBefore = RouteSnapshot.Parse(nodes.Skip(visit), now);
                        walk = walk.Take(visit + 1).Concat(alternative).ToArray();
                        nodes = Nodes(walk, sdkScale);
                    }
                    var route = RouteSnapshot.Parse(nodes.Skip(visit), now);
                    state = state.Accept(route);
                    double remaining = nodes[visit].DistanceToEndMeters - walk[visit].Meters * fraction * sdkScale;
                    simulatedRemaining = remaining / sdkScale;
                    var vehicle = Pose(step, roadLane, fraction, remaining, now);
                    if (routeBefore is not null)
                        reroutes.Add(new { visit, fraction, session = "route-audit", at = now, vehicle.X, vehicle.Z,
                            before = routeBefore.Nodes.Select(node => node.Uid.ToString("X16")).ToArray(),
                            after = route.Nodes.Select(node => node.Uid.ToString("X16")).ToArray(),
                            continuityBefore, continuityAfter = state.ContinuityGeneration });
                    currentVisit = visit; currentFraction = fraction; currentX = vehicle.X; currentZ = vehicle.Z;
                    var data = new GameDataSnapshot(vehicle, route, route.Availability, "route-audit", true) { NavigationRoute = state };
                    guidance.Observe(data, now);
                    speech.FinishBatch();
                    var nav = runtime.ProcessFrame(data, map, now).Navigation!;
                    signals.Process(data, map, nav, now);
                    guidance.Tick(data, now);
                    speech.FinishBatch();
                    if (lamps.Length != 0 && binder.Match(data with { TrafficSignals = new(now, lamps) }, map, nav, out _) is {} stop
                        && stoppedAt.Add(stop.Control.Id))
                    {
                        // Supply a stable physical pose and a real-time red countdown to the same binder and timing policy.
                        for (int tenth = 1; tenth <= 15; tenth++)
                        {
                            var waiting = now.AddSeconds(tenth / 10d);
                            var stopped = data with
                            {
                                Vehicle = vehicle with { ReceivedAt = waiting, SpeedMetersPerSecond = 0 },
                                TrafficSignals = new(waiting, lamps.Select(lamp => lamp with { PhaseRemaining = 2 - tenth / 10f }).ToArray())
                            };
                            guidance.Observe(stopped, waiting);
                            signals.Process(stopped, map, nav, waiting);
                            guidance.Tick(stopped, waiting);
                            speech.FinishBatch();
                        }
                        dwell += 1.5;
                    }
                    if (sampleStates && routeNumber % 20 == 1 && visit == 0 && fraction == VisitFractions[0])
                    {
                        var tracker = new PositionSignalTracker();
                        tracker.Update(null, vehicle);
                        dwell += 5.1;
                        var stale = DateTimeOffset.UnixEpoch.AddSeconds(seconds + dwell);
                        var weak = data with { IsVehicleUsable = false, PositionSignal = tracker.Capture(stale) };
                        guidance.Observe(weak, stale);
                        guidance.Tick(weak, stale);
                        speech.FinishBatch();
                    }
                    yield return (nav, runtime.StructureBuildCount > 0, walk[visit], visit, fraction);
                }
                driven += walk[visit].Meters;
            }
        }
        finally
        {
            runtime.Reset();
            signals.Reset();
            binder.Reset();
        }
    }

    private static object Witness(RandomRouteStep step) => new
    {
        owner = step.Owner.ToString("X16"), from = step.From.ToString("X16"), to = step.To.ToString("X16"), type = step.Road is null ? "prefab" : "road",
        step.Entry, step.Exit, step.Meters, curves = step.Lane?.CurveIndices,
        roadStart = step.Road?.Node.GetType().Name, roadEnd = step.Road?.ForwardNode.GetType().Name
    };

    private static RouteNode[] Nodes(IReadOnlyList<RandomRouteStep> walk, double sdkScale)
    {
        var nodes = new RouteNode[walk.Count + 1];
        nodes[^1] = new(walk[^1].To, 0, 0);
        double remaining = 0;
        for (int i = walk.Count - 1; i >= 0; i--)
        {
            remaining += walk[i].Meters * sdkScale;
            nodes[i] = new(walk[i].From, (float)remaining, (float)(remaining / SpeedMetersPerSecond));
        }
        return nodes;
    }

    internal static LanePolyline RoadReplayLine(RandomRouteStep step, RoadNavigationData navigation)
    {
        var road = navigation.Road;
        bool forward = step.From == road.Node.Uid;
        var direction = navigation.Direction(forward);
        double TravelOffset(int order)
        {
            int slot = road.LeftHandTraffic ? direction.LaneCount - 1 - order : order;
            if ((uint)slot >= (uint)direction.LaneCount)
                throw new NavigationContractException($"Replay road {road.Uid:X16}, from {step.From:X16} to {step.To:X16}: lane order {order} is outside the GDM direction's {direction.LaneCount} lanes.");
            return direction.LaneCenterOffsets[slot] * (forward ? 1 : -1);
        }
        double entry = TravelOffset(step.Entry), exit = TravelOffset(step.Exit);
        var reference = direction.Geometry.ToArray();
        if (entry == exit) return new LanePolyline(SignOwnershipGeometry.Offset(reference, entry));
        var center = new LanePolyline(reference);
        return new LanePolyline(reference.Select((_, index) => SignOwnershipGeometry.OffsetAt(reference,
            entry + (exit - entry) * (center.Along[index] / center.Length), index)));
    }

    private static VehicleSnapshot Pose(RandomRouteStep step, LanePolyline? roadLane, double fraction, double remaining, DateTimeOffset now)
    {
        Vector3 position, direction;
        if (roadLane is not null)
        {
            double station = roadLane.Length * fraction;
            position = roadLane.At(station);
            direction = roadLane.Heading(station);
        }
        else
        {
            var points = step.Lane!.Points;
            double ahead = step.Meters * fraction;
            int i = 1;
            for (; i < points.Count; i++)
            {
                double length = Vector3.Distance(points[i-1], points[i]);
                if (length > 0 && ahead <= length) break;
                ahead -= length;
            }
            if (i == points.Count) throw new InvalidDataException($"Lane {step.Owner:X16} has no segment at fraction {fraction}.");
            direction = points[i] - points[i - 1];
            position = Vector3.Lerp(points[i - 1], points[i], (float)(ahead / direction.Length()));
        }
        return new(position.X, position.Y, position.Z, Math.Atan2(-direction.X, -direction.Z) / Math.Tau, SpeedMetersPerSecond,
            remaining, true, false, (ulong)(now - DateTimeOffset.UnixEpoch).Ticks / 10, now);
    }
}
