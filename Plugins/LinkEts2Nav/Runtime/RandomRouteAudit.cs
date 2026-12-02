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
    private sealed record Step(ulong Owner, ulong From, ulong To, int Entry, int Exit, int Inputs, int Outputs,
        double Meters, Road? Road, PrefabLanePath? Lane);

    public static int Run(NearbyCameraScanner scanner, Vector3 center, float radius, int count, int seed, string? output,
        Func<IReadOnlyList<SpeechUtterance>, int>? sampleSpeech = null, CancellationToken token = default,
        Action<string>? log = null)
    {
        var random = new Random(seed);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failures = new List<object>();
        var unmatched = new List<object>();
        var unmatchedSamples = new List<object>();
        var unplanned = new List<object>();
        var speechRoutes = new List<object>();
        long frames = 0, matchedFrames = 0, completeLaneFrames = 0;
        int attempts = 0, finished = 0, matchedRoutes = 0, routesWithPrefabs = 0, prefabStarts = 0, prefabSeams = 0;
        string stage = "map scan";
        try
        {
            scanner.Data.PrepareSignAssociations(token, log ?? Console.Error.WriteLine);
            var map = scanner.ReadNearby(center, radius, token);
            stage = "route generation";
            var data = scanner.Data;
            double sdkScale = map.Map.NormalScale;
            if (!double.IsFinite(sdkScale) || sdkScale <= 0) throw new InvalidDataException("Invalid world-to-SDK distance scale.");
            var estimator = scanner.JourneyEstimator ?? new RouteJourneyEstimator(data.Map, data.SpeedLimits.RoadCategoryLimit,
                JourneyEstimationCalibration.PrefabDistanceFactor, scanner.Ferries, (p,a,b) => data.GetPrefabPassageLengths(p.Uid,a,b));
            var steps = Traversals(map, data).OrderBy(s => s.Owner).ThenBy(s => s.From).ThenBy(s => s.To)
                .ThenBy(s => s.Entry).ThenBy(s => s.Exit).ToArray();
            var successors = steps.ToLookup(step => step.From);
            var starts = steps.Where(s => s.Lane is not null || s.Entry == s.Exit).ToArray();
            while (starts.Length > 0 && seen.Count < count && attempts < (long)count * 100)
            {
                token.ThrowIfCancellationRequested();
                attempts++;
                var walk = new List<Step> { starts[random.Next(starts.Length)] };
                int limit = random.Next(1, 49);
                while (walk.Count < limit)
                {
                    var last = walk[^1];
                    var next = successors[last.To].Where(s => Connects(last, s)).ToArray();
                    if (next.Length == 0) break;
                    walk.Add(next[random.Next(next.Length)]);
                }
                var nodes = Nodes(walk, sdkScale);
                string key = string.Join('-', nodes.Select(n => n.Uid.ToString("X16")));
                if (!seen.Add(key)) continue;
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
                var traversed = new List<Step>();
                var cues = new List<SpeechUtterance>();
                bool replayed = false;
                try
                {
                    foreach (var (nav, hasStructure, step, visit, fraction) in Replay(walk, nodes, successors, map, estimator,
                        sdkScale, played, reroutes, cues, sampleSpeech is not null, seen.Count, token))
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
                    if (output is not null) speechRoutes.Add(new { attempt = attempts, nodes = key,
                        steps = traversed.Select(s => new { owner = s.Owner.ToString("X16"), from = s.From.ToString("X16"), to = s.To.ToString("X16"),
                            type = s.Road is null ? "prefab" : "road", entry = s.Entry, exit = s.Exit, inputs = s.Inputs, outputs = s.Outputs }).ToArray(), reroutes, played });
                    finished++;
                    replayed = true;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    int visit = samples / VisitFractions.Length;
                    failures.Add(new { stage = "navigation", attempt = attempts, visit, sample = samples % VisitFractions.Length,
                        nodes = key, step = visit < walk.Count ? Witness(walk[visit]) : null, error = error.ToString() });
                }
                if (replayed && sampleSpeech is not null)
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
        catch (Exception error) when (error is not OperationCanceledException)
        {
            failures.Add(new { stage, error = error.ToString() });
        }

        if (output is not null)
        {
            var report = new { x = center.X, z = center.Z, radius, seed, requested = count, attempts,
                generated = seen.Count, finished, plannedRoutes = finished - unplanned.Count, matchedRoutes, routesWithPrefabs,
                prefabStarts, prefabSeams, frames, matchedFrames, completeLaneFrames, audioMode = "silent-sampling",
                journeyEstimate = sampleSpeech is null ? "navigation-map" : "simulated-physical-route",
                failures, unplanned, unmatched, unmatchedSamples, speechRoutes };
            var path = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Seed {seed}: generated {seen.Count}/{count}, finished {finished}, unplanned {unplanned.Count}, matched {matchedRoutes}, failures {failures.Count}. {path}");
        }
        if (finished != count || failures.Count != 0 || unplanned.Count != 0) return 1;
        return unmatched.Count == 0 ? 0 : 2;
    }

    private static IEnumerable<(NavigationDiagnostic Navigation, bool HasStructure, Step Step, int Visit, double Fraction)> Replay(
        IReadOnlyList<Step> walk, RouteNode[] nodes, ILookup<ulong, Step> successors,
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
        var warnings = new WarningPipeline(guidance: guidance);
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
                foreach (double fraction in VisitFractions)
                {
                    token.ThrowIfCancellationRequested();
                    double seconds = (driven + walk[visit].Meters * fraction) / SpeedMetersPerSecond;
                    var now = DateTimeOffset.UnixEpoch.AddSeconds(seconds + dwell);
                    RouteSnapshot? routeBefore = null;
                    long continuityBefore = state.ContinuityGeneration;
                    if (sampleStates && reroutes.Count == 0 && visit > 0 && fraction == .5
                        && Alternative(walk, visit, successors) is {} alternative)
                    {
                        routeBefore = RouteSnapshot.Parse(nodes.Skip(visit), now);
                        walk = alternative;
                        nodes = Nodes(walk, sdkScale);
                    }
                    var route = RouteSnapshot.Parse(nodes.Skip(visit), now);
                    state = state.Accept(route);
                    double remaining = nodes[visit].DistanceToEndMeters - walk[visit].Meters * fraction * sdkScale;
                    simulatedRemaining = remaining / sdkScale;
                    var vehicle = Pose(walk[visit], fraction, remaining, now);
                    if (routeBefore is not null)
                        reroutes.Add(new { visit, fraction, session = "route-audit", at = now, vehicle.X, vehicle.Z,
                            before = routeBefore.Nodes.Select(node => node.Uid.ToString("X16")).ToArray(),
                            after = route.Nodes.Select(node => node.Uid.ToString("X16")).ToArray(),
                            continuityBefore, continuityAfter = state.ContinuityGeneration });
                    currentVisit = visit; currentFraction = fraction; currentX = vehicle.X; currentZ = vehicle.Z;
                    var data = new GameDataSnapshot(vehicle, route, route.Availability, "route-audit", true) { NavigationRoute = state };
                    guidance.Observe(data, now);
                    speech.FinishBatch();
                    var nav = runtime.Process(data, map, now);
                    warnings.Process(data, map, now);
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
            warnings.Reset();
            signals.Reset();
            binder.Reset();
        }
    }

    private static IReadOnlyList<Step>? Alternative(IReadOnlyList<Step> walk, int visit, ILookup<ulong, Step> successors)
    {
        if (visit + 1 >= walk.Count) return null;
        var anchor = walk[visit];
        var visited = walk.Take(visit + 1).Select(step => step.From).Append(anchor.To).ToHashSet();
        // Retain the occupied corridor and change the next physical junction branch.
        var next = successors[anchor.To].FirstOrDefault(step => step.To != walk[visit + 1].To
            && step.To != walk[^1].To && !visited.Contains(step.To) && Connects(anchor, step));
        if (next is null) return null;
        var result = walk.Take(visit + 1).Append(next).ToList();
        visited.Add(next.To);
        while (result.Count < visit + 5)
        {
            var last = result[^1];
            var further = successors[last.To].FirstOrDefault(step => step.To != walk[^1].To
                && !visited.Contains(step.To) && Connects(last, step));
            if (further is null) break;
            result.Add(further);
            visited.Add(further.To);
        }
        return result;
    }

    private static object Witness(Step step) => new
    {
        owner = step.Owner.ToString("X16"), type = step.Road is null ? "prefab" : "road",
        step.Entry, step.Exit, step.Meters, curves = step.Lane?.CurveIndices,
        roadStart = step.Road?.Node.GetType().Name, roadEnd = step.Road?.ForwardNode.GetType().Name
    };

    private static IEnumerable<Step> Traversals(NearbyMapSnapshot map, GameDataManager data)
    {
        foreach (var road in map.Map.MapItems.Values.OfType<Road>().Where(r => r.ShowInUiMap && !r.GpsAvoid))
        {
            if (road.Node is not Node || road.ForwardNode is not Node || !float.IsFinite(road.Length) || road.Length <= 0) continue;
            var traffic = data.SpeedLimits.RoadTrafficDirections(road);
            foreach (bool forward in new[] { true, false })
            {
                if ((forward ? traffic.Forward : traffic.Reverse) != true ||
                    data.SpeedLimits.RoadLanePlayerAccess(road, forward) is not { Count: > 0 } lanes) continue;
                var from = forward ? road.Node : road.ForwardNode;
                var to = forward ? road.ForwardNode : road.Node;
                for (int entry = 0; entry < lanes.Count; entry++)
                    for (int exit = 0; exit < lanes.Count; exit++)
                        if (Enumerable.Range(Math.Min(entry, exit), Math.Abs(entry - exit) + 1).All(i => lanes[i] != false))
                            yield return new(road.Uid, from.Uid, to.Uid, entry, exit, lanes.Count, lanes.Count, road.Length, road, null);
            }
        }
        foreach (var group in map.PrefabPaths.SelectMany(e => e.LanePaths).GroupBy(p => p.PrefabUid))
        {
            var prefab = data.GetPrefab(group.Key)!;
            if (!prefab.Instance.ShowInUiMap) continue;
            // Access filtering can renumber a surviving lane. Match its original PPD slot before comparing road lane order.
            var physical = PrefabPathGeometry.Build(prefab.Instance, prefab.Description!).SelectMany(e => e.LanePaths)
                .ToDictionary(p => (p.EntryNodeUid, p.EntryLane, p.ExitNodeUid, p.ExitLane));
            foreach (var lane in group)
            {
                if (data.Map.GetNode(lane.EntryNodeUid) is not Node || data.Map.GetNode(lane.ExitNodeUid) is not Node ||
                    !double.IsFinite(lane.LengthMeters) || lane.LengthMeters <= 0) continue;
                var port = physical[(lane.EntryNodeUid, lane.EntryLane, lane.ExitNodeUid, lane.ExitLane)];
                yield return new(group.Key, lane.EntryNodeUid, lane.ExitNodeUid, port.EntryOrder, port.ExitOrder,
                    port.EntryLaneCount, port.ExitLaneCount, lane.LengthMeters, null, lane);
            }
        }
    }

    private static bool Connects(Step before, Step after)
    {
        if (before.Owner == after.Owner) return false;
        if (before.Lane is {} left && after.Lane is {} right)
            return LaneRouteConnections.Between(left, right, adjacent: true).Same;
        return before.Outputs == after.Inputs && before.Exit == after.Entry;
    }

    private static RouteNode[] Nodes(IReadOnlyList<Step> walk, double sdkScale)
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

    private static VehicleSnapshot Pose(Step step, double fraction, double remaining, DateTimeOffset now)
    {
        Vector3 position, direction;
        if (step.Road is {} road)
        {
            bool forward = step.From == road.Node.Uid;
            float t = (float)(forward ? fraction : 1 - fraction);
            position = road.InterpolateCurve(t).Position;
            direction = road.InterpolateCurve(t + .001f).Position - road.InterpolateCurve(t - .001f).Position;
            if (!forward) direction = -direction;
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
