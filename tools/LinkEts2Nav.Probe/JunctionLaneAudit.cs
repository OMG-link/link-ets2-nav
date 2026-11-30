using System.Numerics;
using TruckLib.Models.Ppd;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class JunctionLaneAudit
{
    public static int Run(string[] arguments, TextWriter output, TextWriter error)
    {
        if (arguments.Contains("--help"))
        {
            output.WriteLine("Usage: audit-junction-lanes --game-path <ETS2 directory> --output <report.json> [--review-cases <cases.tsv>]");
            output.WriteLine("Scans the base map and all installed official DLC twice, with original and masked controls. Exit codes: 0 pass, 1 scan failure, 2 usage error.");
            return 0;
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < arguments.Length; i += 2)
        {
            if (i + 1 == arguments.Length || arguments[i] is not ("--game-path" or "--output" or "--review-cases")
                || !options.TryAdd(arguments[i], arguments[i + 1]))
            {
                error.WriteLine("Invalid options. Run audit-junction-lanes --help.");
                return 2;
            }
        }
        if (!options.TryGetValue("--game-path", out string? root) || !options.TryGetValue("--output", out string? report))
        {
            error.WriteLine("Both --game-path and --output are required.");
            return 2;
        }
        try
        {
            return Scan(Path.GetFullPath(root), Path.GetFullPath(report), options.GetValueOrDefault("--review-cases"), output);
        }
        catch (Exception exception)
        {
            error.WriteLine(exception);
            return 1;
        }
    }

    private static int Scan(string root, string report, string? reviewCases, TextWriter output)
    {
        string version = GameDataManager.ReadGameVersion(root)
            ?? throw new InvalidDataException("The game executable has no file version.");
        var archives = OfficialArchiveMount.FindInstalledArchives(root);
        using var mount = new OfficialArchiveMount(archives);
        using var data = new GameDataManager(mount.FileSystem) { MapVersion = version };
        var definitions = new SpeedLimitDefinitionReader(data);
        using var evidence = new SectorReadEvidence();
        var map = new AuditMap(evidence);
        var sectors = mount.FileSystem.GetFiles("/map/europe").Where(path => Path.GetExtension(path) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(sector => sector.X).ThenBy(sector => sector.Z).ToArray();
        if (sectors.Length == 0) throw new InvalidDataException("No official Europe map sectors were found.");
        map.Read("/map/europe.mbd", mount.FileSystem, sectors);
        evidence.End();
        var failures = evidence.Failures.Select(item => new Failure(null, null, null, null, $"{item.Key}: {item.Value}")).ToList();
        foreach (var sector in sectors.Except(map.Sectors.Keys))
            failures.Add(new(null, null, null, null, $"Missing sector {sector}"));

        var referenced = map.MapItems.Values.SelectMany(HostMapView.NodesOf).Select(node => node.Uid).ToHashSet();
        var nodes = map.Nodes.Where(pair => referenced.Contains(pair.Key)).ToDictionary();
        map.Nodes.Clear();
        IReadOnlyList<MapItem> Connected(ulong uid) => nodes.GetValueOrDefault(uid) is { } node
            ? new[] { node.BackwardItem, node.ForwardItem }.OfType<MapItem>().Select(item => map.MapItems.GetValueOrDefault(item.Uid))
                .OfType<MapItem>().DistinctBy(item => item.Uid).ToArray()
            : [];

        var roadCache = new Dictionary<ulong, DirectedRoad[]>();
        DirectedRoad[] Directed(Road road)
        {
            if (roadCache.TryGetValue(road.Uid, out var cached)) return cached;
            var points = Enumerable.Range(0, 17).Select(i => road.InterpolateCurve(i / 16f).Position).ToArray();
            var roads = new List<DirectedRoad>(2);
            if (definitions.RoadPlayerAccess(road, true) != false)
                roads.Add(new(road.Uid.ToString("X16"), road.Node.Uid, road.ForwardNode.Uid, points) { RoadType = road.RoadType.ToString() });
            if (definitions.RoadPlayerAccess(road, false) != false)
                roads.Add(new(road.Uid.ToString("X16") + ":reverse", road.ForwardNode.Uid, road.Node.Uid, points.Reverse().ToArray()) { RoadType = road.RoadType.ToString() });
            return roadCache[road.Uid] = roads.ToArray();
        }

        var prefabs = map.MapItems.Values.OfType<Prefab>().ToArray();
        var sources = new List<PrefabPermissionSource>(prefabs.Length);
        var resources = new Dictionary<ulong, string>();
        foreach (var prefab in prefabs)
        {
            string? resource = data.World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor;
            try
            {
                if (data.GetPrefabNavigationDescription(prefab, resource) is not { } descriptor)
                    throw new InvalidDataException("No navigation descriptor in the effective prefab definition.");
                resources.Add(prefab.Uid, resource!);
                sources.Add(new(prefab, descriptor));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NavigationContractException)
            {
                failures.Add(new($"{prefab.Uid:X16}", resource, null, null, exception.Message));
            }
        }
        output.WriteLine($"Read {map.Sectors.Count}/{sectors.Length} sectors and {sources.Count}/{prefabs.Length} prefab descriptors.");
        var permissions = PrefabPlayerAccessWindow.Build(sources, definitions.RoadLanePlayerAccess,
            definitions.RoadPlayerAccess, definitions.RulePlayerAccess, Connected);
        var maskedSources = sources.Select(source => source with { Descriptor = MaskRoadControls(source.Descriptor) }).ToArray();
        var maskedPermissions = PrefabPlayerAccessWindow.Build(maskedSources, definitions.RoadLanePlayerAccess,
            definitions.RoadPlayerAccess, definitions.RulePlayerAccess, Connected);
        RoundaboutMapIndex Rings(IReadOnlyDictionary<ulong, PrefabPlayerProjection> projections)
        {
            var index = new RoundaboutMapIndex();
            foreach (var source in sources)
                index.AddPrefab(source.Prefab, projections[source.Prefab.Uid], resources[source.Prefab.Uid]);
            foreach (var road in map.MapItems.Values.OfType<Road>()) index.AddRoad(road, definitions);
            index.BuildNewSectors(sectors);
            return index;
        }
        var ringIndex = Rings(permissions);
        var maskedRingIndex = Rings(maskedPermissions);
        var ringMembers = ringIndex.Structures.SelectMany(ring => ring.PrefabUids).ToHashSet();
        // A ring search also reaches loaded dead ends. Validate only the native
        // object dependencies, using the full-map inventory rather than a window.
        foreach (ulong boundary in ringIndex.UnresolvedBoundaryNodes.Values.SelectMany(nodes => nodes).Distinct())
        {
            if (!nodes.TryGetValue(boundary, out var node) || new[] { node.BackwardItem, node.ForwardItem }
                .OfType<MapItem>().Any(item => !map.MapItems.ContainsKey(item.Uid) && !map.Filtered.Contains(item.Uid)))
                failures.Add(new(null, null, $"{boundary:X16}", null, "Roundabout boundary references an unread map object."));
        }
        output.WriteLine($"Identified {ringIndex.Structures.Count} roundabouts with {ringMembers.Count} prefab members.");
        var inventory = sources.Select(source => Inventory(source.Prefab, permissions[source.Prefab.Uid].Descriptor))
            .ToArray();
        int expected = inventory.Sum(instance => instance.Approaches.Sum(approach => approach.Exits.Length));
        var results = new List<PassageResult>(expected);
        var laneEvidence = new List<LaneEvidence>();
        var ringByMember = ringIndex.Structures.SelectMany(ring => ring.PrefabUids.Select(uid => (uid, ring.Id)))
            .ToLookup(pair => pair.uid, pair => pair.Id);
        var maskedRingByMember = maskedRingIndex.Structures.SelectMany(ring => ring.PrefabUids.Select(uid => (uid, ring.Id)))
            .ToLookup(pair => pair.uid, pair => pair.Id);
        var boundaryCounts = new Dictionary<JunctionLanePointKind, int>();
        int comparedCombinations = 0;
        int annotatedCombinations = 0;
        int independenceFailures = 0;
        int signalCombinations = 0;
        int markedCombinations = 0;
        int markedModelCombinations = 0;
        foreach (var instance in inventory)
        {
            var prefab = instance.Prefab;
            var descriptor = instance.Descriptor;
            string resource = resources[prefab.Uid];
            var rings = ringByMember[prefab.Uid].ToArray();
            string? instanceFailure = null;
            bool ringMatches = rings.Order().SequenceEqual(maskedRingByMember[prefab.Uid].Order());
            (PrefabJunctionInfo Junction, JunctionLaneAnalyzer? Analyzer)? analysis = null;
            (PrefabJunctionInfo Junction, JunctionLaneAnalyzer? Analyzer)? maskedAnalysis = null;
            var maskedAccess = maskedPermissions[prefab.Uid];
            var masked = maskedAccess.Descriptor;
            bool annotated = prefab.SemaphoreProfile.Value != 0 || prefab.CustomSemaphores || HasRoadControls(descriptor);
            if (annotated) annotatedCombinations += instance.Approaches.Sum(approach => approach.Exits.Length);
            bool markedModel = descriptor.Signs.Any(sign =>
            {
                string model = sign.Model.ToString();
                var definition = data.World.Signs.GetValueOrDefault(model);
                return Path.GetFileNameWithoutExtension(definition?.Descriptor ?? model).Split('.')
                    .Any(part => part is "stop_line" or "stopline" or "give_way_line" or "yield_line");
            });
            if (markedModel) markedModelCombinations += instance.Approaches.Sum(approach => approach.Exits.Length);
            string context = $"map {version}, {resource}";
            if (rings.Length == 0 && instance.Approaches.Length > 0)
            {
                try
                {
                    analysis = JunctionLanePlanning.Analyze(prefab, descriptor, context);
                    maskedAnalysis = WithoutInstanceControls(prefab, () => JunctionLanePlanning.Analyze(prefab, masked, context));
                }
                catch (Exception exception) when (exception is NavigationContractException or InvalidDataException or IOException)
                { instanceFailure = exception.Message; }
            }
            IReadOnlyList<DirectedRoad>? geometry = null;
            IReadOnlyList<DirectedRoad>? maskedGeometry = null;
            foreach (var approach in instance.Approaches)
            {
                string? reason = instanceFailure;
                string? category = null;
                string? basis = null;
                DirectedRoad[]? passages = null;
                DirectedRoad[]? planningGraph = null;
                var detector = new NavigationManeuverDetector();
                JunctionLaneLayout? layout = null;
                if (approach.ControlCurves.Length > 0) signalCombinations += approach.Exits.Length;
                if (approach.MarkedCurves.Length > 0) markedCombinations += approach.Exits.Length;
                if (!ringMatches)
                {
                    independenceFailures += approach.Exits.Length;
                    reason = "Masking semaphore and marking data changed roundabout classification.";
                }
                else if (rings.Length > 0)
                {
                    comparedCombinations += approach.Exits.Length;
                    category = "Roundabout";
                    basis = string.Join(',', rings);
                }
                else if (reason is null)
                {
                    try
                    {
                        var facts = analysis!.Value;
                        bool expectedFork = approach.Exits.Count(exit => exit != approach.Entry) >= 2;
                        bool needsLayout = approach.CrossingCurves.Length > 0;
                        bool hasFork = false, maskedHasFork = false;
                        if (expectedFork && !needsLayout)
                        {
                            geometry ??= PrefabPathGeometry.Build(prefab, descriptor);
                            maskedGeometry ??= WithoutInstanceControls(prefab, () => PrefabPathGeometry.Build(prefab, masked));
                            hasFork = geometry.FirstOrDefault(path => path.StartNodeUid == approach.Entry)?.ForkInfo is { Branches.Count: >= 2 };
                            maskedHasFork = maskedGeometry.FirstOrDefault(path => path.StartNodeUid == approach.Entry)?.ForkInfo is { Branches.Count: >= 2 };
                        }
                        var planned = JunctionLanePlanning.PlanApproach(facts.Junction, facts.Analyzer, approach.Index, hasFork);
                        layout = planned.Layout;
                        var maskedFacts = maskedAnalysis!.Value;
                        var maskedPlan = WithoutInstanceControls(prefab, () =>
                            JunctionLanePlanning.PlanApproach(maskedFacts.Junction, maskedFacts.Analyzer, approach.Index, maskedHasFork));
                        comparedCombinations += approach.Exits.Length;
                        if (permissions[prefab.Uid].CacheKey != maskedAccess.CacheKey
                            || planned.Junction != (maskedPlan.Junction with { InterfaceWidths = planned.Junction.InterfaceWidths })
                            || !SameLayout(layout, maskedPlan.Layout))
                        {
                            independenceFailures += approach.Exits.Length;
                            throw new NavigationContractException("Masking semaphore and marking data changed the native lane result.");
                        }
                        if (planned.Junction.IsRampJunction != (expectedFork && !needsLayout))
                            throw new NavigationContractException("The native outlet inventory and production fork classification disagree.");
                        if (LayoutFailure(needsLayout, approach.Exits, layout) is { } failure)
                            throw new NavigationContractException(failure);
                        if (layout is not null)
                        {
                            category = "Junction";
                            basis = layout.Boundary.ToString();
                            if (!PrefabPlacement.TryCreate(prefab, descriptor, out var placement))
                                throw new NavigationContractException("The native approach has no placement.");
                            laneEvidence.Add(new($"{prefab.Uid:X16}", $"{approach.Entry:X16}", layout.Lanes
                                .Select((lane, rank) => new RankedLane(rank + 1, lane.Curve, lane.Lateral, lane.Exits.Order().ToArray(), lane.Points)).ToArray()));
                            VerifyPoints(prefab, descriptor, placement, approach, instance, layout);
                            foreach (var point in layout.Lanes.SelectMany(lane => lane.Points))
                                boundaryCounts[point.Kind] = boundaryCounts.GetValueOrDefault(point.Kind) + 1;
                        }
                        else if (planned.Junction.IsRampJunction)
                        {
                            category = "Ramp";
                            basis = "Native fork with multiple outlets and no crossing";
                        }
                        else
                        {
                            category = "Passage";
                            basis = "Native connections with no crossing or fork";
                        }
                        if (category is "Junction" or "Ramp")
                        {
                            geometry ??= PrefabPathGeometry.Build(prefab, descriptor);
                            passages = geometry.Where(path => path.StartNodeUid == approach.Entry)
                                .Select(path => path with { Junction = planned.Junction, JunctionLanes = layout }).ToArray();
                            if (layout is not null)
                                planningGraph = [.. passages, .. geometry.Where(path => path.StartNodeUid != approach.Entry),
                                    .. approach.Exits.Append(approach.Entry).SelectMany(Connected).OfType<Road>()
                                        .DistinctBy(road => road.Uid).SelectMany(Directed)];
                        }
                    }
                    catch (Exception exception) when (exception is NavigationContractException or InvalidDataException or NotSupportedException)
                    {
                        reason = exception.Message;
                    }
                }
                foreach (ulong exit in approach.Exits)
                {
                    string? failure = reason;
                    string? action = null;
                    string? instruction = null;
                    bool laneOnly = false;
                    string? noAction = null;
                    double? confirmed = null;
                    double? length = null;
                    bool? nativeContinuous = null;
                    if (failure is null && passages is not null)
                    {
                        try
                        {
                            var passage = passages.SingleOrDefault(path => path.EndNodeUid == exit)
                                ?? throw new NavigationContractException("The native outlet has no production passage.");
                            if (category == "Ramp" && exit != approach.Entry)
                            {
                                var branch = passage.ForkInfo?.Branches.SingleOrDefault(branch => branch.ExitNode == exit);
                                if (branch is null || !branch.EntryLanes.ToHashSet().SetEquals(passage.LanePaths.Select(path => path.EntryLane)))
                                    throw new NavigationContractException("Native ramp inheritance did not cover the reachable branch.");
                            }
                            if (layout is not null)
                            {
                                VerifyNativePassage(descriptor, approach, instance, passage);
                                nativeContinuous = true;
                                instruction = layout.Instruction(exit);
                                var sequence = detector.FindSequence([passage], 0, planningGraph!, out double reached, out bool unresolved);
                                var maneuver = sequence.SingleOrDefault();
                                length = RouteGeometry.Length(passage);
                                confirmed = reached;
                                if (unresolved || Math.Abs(reached - length.Value) > .001)
                                    throw new NavigationContractException($"Continuous passage planning reached {reached:F3} of {length:F3} m (unresolved join: {unresolved}).");
                                action = maneuver?.Kind.ToString();
                                if (maneuver is null)
                                {
                                    noAction = detector.JunctionNoActions.TryGetValue(0, out var explanation)
                                        ? explanation.ToString()
                                        : null;
                                    if (noAction is null) throw new NavigationContractException("No action or reason for the complete native passage.");
                                }
                                laneOnly = maneuver?.JunctionLaneInstruction == "请" + instruction && instruction is not null;
                                if (ActionFailure(instruction, maneuver) is { } suppressed)
                                    throw new NavigationContractException(suppressed);
                            }
                        }
                        catch (Exception exception) when (exception is NavigationContractException or InvalidDataException or NotSupportedException)
                        {
                            failure = exception.Message;
                        }
                    }
                    results.Add(new($"{prefab.Uid:X16}", resource, $"{approach.Entry:X16}", $"{exit:X16}",
                        approach.Inputs, approach.ControlCurves, approach.CrossingCurves, approach.MarkedCurves, category,
                        basis, action, instruction, layout?.Lanes.Count, failure) { LaneOnly = laneOnly, NoActionReason = noAction, ConfirmedMeters = confirmed, PassageMeters = length, NativeContinuous = nativeContinuous });
                    if (failure is not null)
                        failures.Add(new($"{prefab.Uid:X16}", resource, $"{approach.Entry:X16}", $"{exit:X16}", failure));
                }
            }
        }
        int distinctCombinations = results.Select(row => (row.PrefabUid, row.Approach, row.Exit)).Distinct().Count();
        if (distinctCombinations != results.Count)
            failures.Add(new(null, null, null, null, $"The report contains {results.Count - distinctCombinations} duplicate approach/outlet rows."));
        var review = VerifyReviewCases(reviewCases, version, results, failures);
        var result = new
        {
            GameVersion = version, Archives = archives.Select(Path.GetFileName), ExpectedSectors = sectors.Length,
            ReadSectors = map.Sectors.Count, PlacedPrefabs = prefabs.Length, ReadDescriptors = sources.Count,
            Roundabouts = ringIndex.Structures.Count, RoundaboutPrefabs = ringMembers.Count,
            ExpectedCombinations = expected, ResultCount = results.Count, DistinctCombinations = distinctCombinations,
            ResultsByClassification = results.GroupBy(row => row.Classification ?? "Unclassified").ToDictionary(group => group.Key, group => group.Count()),
            NativeControlCombinations = results.Count(row => row.ControlCurves.Length > 0),
            LaneSelections = results.Count(row => row.Selection is not null), PointEvidenceCounts = boundaryCounts,
            ControlIndependence = new
            {
                ComparedCombinations = comparedCombinations, AnnotatedCombinations = annotatedCombinations,
                SignalCombinations = signalCombinations, MarkingRuleCombinations = markedCombinations,
                MarkingModelCombinations = markedModelCombinations, Failures = independenceFailures
            },
            LaneOnlyActions = results.Count(row => row.Action == nameof(ManeuverKind.ChooseLanes) && row.LaneOnly),
            ReviewCases = review, Failures = failures, Results = results, LaneEvidence = laneEvidence
        };
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        using var outputFile = File.Create(report);
        var json = new JsonSerializerOptions();
        json.Converters.Add(new JsonStringEnumConverter());
        JsonSerializer.Serialize(outputFile, result, json);
        output.WriteLine($"{results.Count}/{expected} native approach/outlet combinations, {failures.Count} failures.");
        return failures.Count == 0 && results.Count == expected && comparedCombinations == expected ? 0 : 1;
    }

    private static void VerifyNativePassage(PrefabDescriptor descriptor, ApproachEvidence approach,
        InstanceEvidence instance, DirectedRoad passage)
    {
        var prefab = instance.Prefab;
        int target = Enumerable.Range(0, prefab.Nodes.Count).Single(index => prefab.Nodes[index].Uid == passage.EndNodeUid);
        var outlets = descriptor.Nodes[(target + prefab.Origin) % descriptor.Nodes.Count].OutputLines;
        if (passage.LanePaths.Count == 0 || passage.LanePaths.Any(lane =>
            lane.EntryNodeUid != approach.Entry || lane.ExitNodeUid != passage.EndNodeUid
            || lane.CurveIndices.Count == 0 || !approach.Inputs.Contains(lane.CurveIndices[0])
            || !outlets.Contains(lane.CurveIndices[^1])
            || lane.CurveIndices.Zip(lane.CurveIndices.Skip(1)).Any(pair => !descriptor.NavCurves[pair.First].NextLines.Contains(pair.Second))))
            throw new NavigationContractException("The confirmed passage does not follow a continuous native lane from approach to outlet.");
    }

    private static IReadOnlyList<object> VerifyReviewCases(string? path, string gameVersion,
        IReadOnlyList<PassageResult> results, List<Failure> failures)
    {
        if (path is null) return [];
        var lines = File.ReadAllLines(path);
        if (lines.Length < 2) throw new InvalidDataException("The review manifest has no regression cases.");
        if (gameVersion.Split(' ')[0] != lines[0]) return [];
        var inventory = results.ToLookup(row => (row.PrefabUid, row.Approach, row.Exit));
        var review = new List<object>();
        var seen = new HashSet<(string, string, string, string)>();
        foreach (var line in lines.Skip(1))
        {
            var columns = line.Split('\t');
            if (columns.Length != 5 || columns[0] is not ("bypass" or "bend")
                || !seen.Add((columns[0], columns[1], columns[2], columns[3])))
                throw new InvalidDataException($"Invalid or duplicate review manifest row: {line}");
            var (type, prefab, approach, exit, selection) = (columns[0], columns[1], columns[2], columns[3], columns[4]);
            var matches = inventory[(prefab, approach, exit)].ToArray();
            var row = matches.Length == 1 ? matches[0] : null;
            string? reason = row switch
            {
                null => "The recorded review passage is missing from the independent map inventory.",
                { Failure: not null } => row.Failure,
                _ when type == "bypass" && (row.Selection != selection || row.Action is null)
                    => $"The bypass must announce '{selection}', got '{row.Selection ?? "<none>"}'.",
                _ when type == "bend" && (row.NativeContinuous != true || row.ConfirmedMeters is not { } confirmed || row.PassageMeters is not { } length
                    || Math.Abs(confirmed - length) > .001 || row.Action is null && row.NoActionReason is null)
                    => "The winding passage has no complete plan and action conclusion.",
                _ when prefab == "4A12BCD46386710C" && approach == "4A12BCE0CE866450"
                    && exit == "4A12BCE8F186813D" && row.LaneCount != 3 => "The representative approach must have three physical lanes.",
                _ when prefab == "2F99E81891875042" && approach == "2F99E8180247DA78" && exit == "2F99E8188847DA79"
                    && row.ConfirmedMeters is not (>= 39.6 and <= 39.8) => "The representative winding passage must confirm about 39.7 m.",
                _ => null
            };
            if (reason is not null) failures.Add(new(prefab, row?.Resource, approach, exit, reason));
            review.Add(new { Type = type, PrefabUid = prefab, Approach = approach, Exit = exit,
                ExpectedSelection = type == "bypass" ? selection : null, Actual = row, Failure = reason });
        }
        return review;
    }

    private static TResult WithoutInstanceControls<TResult>(Prefab prefab, Func<TResult> run)
    {
        var profile = prefab.SemaphoreProfile;
        bool custom = prefab.CustomSemaphores;
        try
        {
            prefab.SemaphoreProfile = default;
            prefab.CustomSemaphores = false;
            return run();
        }
        finally
        {
            prefab.SemaphoreProfile = profile;
            prefab.CustomSemaphores = custom;
        }
    }

    private static bool IsStopMarkingRule(NavCurve curve) => curve.TrafficRule.ToString() is "cross_line" or "cross_line_s";

    private static bool HasRoadControls(PrefabDescriptor descriptor)
        => descriptor.Semaphores.Count > 0 || descriptor.Signs.Count > 0
            || descriptor.NavCurves.Any(curve => curve.SemaphoreId >= 0 || IsStopMarkingRule(curve));

    internal static PrefabDescriptor MaskRoadControls(PrefabDescriptor descriptor)
    {
        if (!HasRoadControls(descriptor)) return descriptor;
        return new()
        {
            Nodes = descriptor.Nodes, Intersections = descriptor.Intersections, NavNodes = descriptor.NavNodes,
            MapPoints = descriptor.MapPoints, SpawnPoints = descriptor.SpawnPoints, TriggerPoints = descriptor.TriggerPoints,
            NavCurves = descriptor.NavCurves.Select(curve =>
            {
                if (curve.SemaphoreId < 0 && !IsStopMarkingRule(curve)) return curve;
                var masked = new NavCurve
                {
                    Name = curve.Name, LeadsToNodes = curve.LeadsToNodes,
                    StartPosition = curve.StartPosition, EndPosition = curve.EndPosition,
                    StartRotation = curve.StartRotation, EndRotation = curve.EndRotation, Length = curve.Length,
                    SemaphoreId = -1, TrafficRule = IsStopMarkingRule(curve) ? default : curve.TrafficRule,
                    NavNodeIndex = curve.NavNodeIndex, Blinker = curve.Blinker, AllowedVehicles = curve.AllowedVehicles,
                    LowProbability = curve.LowProbability, LimitDisplacement = curve.LimitDisplacement,
                    AdditivePriority = curve.AdditivePriority, PriorityModifier = curve.PriorityModifier
                };
                foreach (int next in curve.NextLines) masked.NextLines.Add(next);
                foreach (int previous in curve.PreviousLines) masked.PreviousLines.Add(previous);
                return masked;
            }).ToList()
        };
    }

    internal static bool SameLayout(JunctionLaneLayout? original, JunctionLaneLayout? masked)
    {
        if (original is null || masked is null) return original is null && masked is null;
        return original.Boundary == masked.Boundary && original.SectionPoint == masked.SectionPoint
            && original.SectionDirection == masked.SectionDirection && original.Lanes.Count == masked.Lanes.Count
            && original.Lanes.Zip(masked.Lanes).All(pair =>
                pair.First.Curve == pair.Second.Curve && pair.First.Position == pair.Second.Position
                && pair.First.Lateral == pair.Second.Lateral && pair.First.Exits.SetEquals(pair.Second.Exits)
                && pair.First.Points.Count == pair.Second.Points.Count
                && pair.First.Points.Zip(pair.Second.Points).All(proof =>
                    proof.First == (proof.Second with { Path = proof.First.Path })
                    && proof.First.Path.SequenceEqual(proof.Second.Path)));
    }

    internal static string? LayoutFailure(bool needsLayout, IReadOnlyCollection<ulong> exits, JunctionLaneLayout? layout)
    {
        if (layout is null) return needsLayout ? "Native crossing evidence has no production lane layout." : null;
        return layout.Lanes.SelectMany(lane => lane.Exits).ToHashSet().SetEquals(exits)
            ? null : "Layout and native graph disagree about reachable exits.";
    }

    internal static string? ActionFailure(string? selection, NavigationManeuver? action)
        => selection is not null && (action?.JunctionLaneInstruction?.EndsWith(selection, StringComparison.Ordinal) != true
            || action.IsMainRoadContinuation) ? "A required lane selection was suppressed by production maneuver planning." : null;

    private static InstanceEvidence Inventory(Prefab prefab, PrefabDescriptor descriptor)
    {
        var nodes = Enumerable.Range(0, prefab.Nodes.Count).Select(index =>
            descriptor.Nodes[(index + prefab.Origin) % descriptor.Nodes.Count]).ToArray();
        var reachableByApproach = nodes.Select(node => PrefabLaneTopology.ReachableCurves(descriptor,
            node.InputLines.Where(curve => curve >= 0))).ToArray();
        var conflicts = InventoryCrossings(descriptor, nodes, reachableByApproach);
        var approaches = new List<ApproachEvidence>();
        for (int index = 0; index < nodes.Length; index++)
        {
            var inputs = nodes[index].InputLines.Where(curve => curve >= 0).ToArray();
            var reachable = reachableByApproach[index];
            var targets = Enumerable.Range(0, nodes.Length).Where(exit => nodes[exit].OutputLines.Any(reachable.Contains))
                .Select(exit => prefab.Nodes[exit].Uid).ToArray();
            if (targets.Length == 0) continue;
            approaches.Add(new(index, prefab.Nodes[index].Uid, inputs, targets,
                reachable.Where(curve => descriptor.NavCurves[curve].SemaphoreId >= 0).Order().ToArray(),
                conflicts.Select(crossing => (int)crossing.CurveId).Where(reachable.Contains).Distinct().Order().ToArray(),
                reachable.Where(curve => IsStopMarkingRule(descriptor.NavCurves[curve])).Order().ToArray()));
        }
        return new(prefab, descriptor, nodes.Count(node => node.InputLines.Any(curve => curve >= 0)
            || node.OutputLines.Any(curve => curve >= 0)), approaches.ToArray(), conflicts, reachableByApproach);
    }

    private static IReadOnlyList<Intersection> InventoryCrossings(PrefabDescriptor descriptor, ControlNode[] nodes,
        HashSet<int>[] reachableByApproach)
    {
        var groups = new List<Intersection>();
        var records = descriptor.Intersections;
        for (int start = 0; start < records.Count; start++)
        {
            uint flags = records[start].Flags.Bits;
            int count = (int)((flags >> 4) & 15);
            if (count < 2 || start + count > records.Count) continue;
            if ((flags & 0x30000) == 0)
            {
                var members = records.Skip(start).Take(count).ToArray();
                if (members.All(member => member.CurveId < descriptor.NavCurves.Count)
                    && members.Select(member => member.CurveId).Distinct().Count() == count)
                {
                    var sources = members.Select(member => Enumerable.Range(0, nodes.Length)
                        .Where(index => reachableByApproach[index].Contains((int)member.CurveId)).ToArray()).ToArray();
                    var exits = members.Select(member =>
                    {
                        var reachable = PrefabLaneTopology.ReachableCurves(descriptor, [(int)member.CurveId]);
                        return Enumerable.Range(0, nodes.Length).Where(index => nodes[index].OutputLines.Any(reachable.Contains)).ToArray();
                    }).ToArray();
                    for (int i = 0; i < count; i++)
                        if (Enumerable.Range(0, count).Any(other => other != i
                            && sources[i].Any(source => sources[other].Any(candidate => candidate != source))
                            && exits[i].Any(exit => exits[other].Any(candidate => candidate != exit))))
                            groups.Add(members[i]);
                }
            }
            start += count - 1;
        }
        return groups;
    }

    internal static bool IsInboundPoint(IReadOnlyList<int> path, int curve, float parameter, int boundary, float limit)
    {
        int at = Array.IndexOf(path.ToArray(), curve);
        int end = Array.IndexOf(path.ToArray(), boundary);
        return at >= 0 && end >= 0 && at <= end && float.IsFinite(parameter) && parameter is >= 0 and <= 1
            && (at < end || parameter <= limit + .00001f);
    }

    private static void VerifyPoints(Prefab prefab, PrefabDescriptor descriptor, PrefabPlacement placement, ApproachEvidence approach,
        InstanceEvidence instance, JunctionLaneLayout layout)
    {
        var reference = layout.Reference ?? throw new NavigationContractException("The lane layout has no shared approach reference.");
        double previous = double.NegativeInfinity;
        var assignedCurves = new HashSet<int>();
        var reportedMovements = new HashSet<(ulong Exit, string Path)>();
        foreach (var lane in layout.Lanes)
        {
            var offsets = new List<double>();
            foreach (int curve in lane.Points.Select(point => point.Curve).Distinct())
                if (!assignedCurves.Add(curve))
                    throw new NavigationContractException($"Native sample curve {curve} was counted as multiple physical lanes.");
            if (lane.Points.Count == 0 || !lane.Points.Select(point => point.Exit).ToHashSet().SetEquals(lane.Exits))
                throw new NavigationContractException("A physical lane lacks native path evidence for its outlets.");
            foreach (var point in lane.Points)
            {
                var path = point.Path.ToArray();
                if (!reportedMovements.Add((point.Exit, string.Join(',', path))))
                    throw new NavigationContractException($"Native movement to {point.Exit:X16} was assigned more than once.");
                int outlet = Enumerable.Range(0, prefab.Nodes.Count).FirstOrDefault(index => prefab.Nodes[index].Uid == point.Exit, -1);
                if (outlet < 0 || path.Length == 0 || !approach.Inputs.Contains(path[0])
                    || !placement.ControlNodes[outlet].OutputLines.Contains(path[^1])
                    || path.Zip(path.Skip(1)).Any(pair => !descriptor.NavCurves[pair.First].NextLines.Contains(pair.Second))
                    || !IsInboundPoint(path, point.Curve, point.Parameter, point.BoundaryCurve, point.BoundaryParameter))
                    throw new NavigationContractException($"Lane sample curve {point.Curve} is outside its native approach boundary.");
                double sampleDistance = DistanceAlong(path, point.Curve, point.Parameter);
                double firstConflict = double.PositiveInfinity;
                double distance = 0;
                foreach (int index in path)
                {
                    foreach (var crossing in instance.Conflicts.Where(crossing => crossing.CurveId == index))
                        firstConflict = Math.Min(firstConflict, Math.Max(0, distance + crossing.Position - crossing.Radius));
                    distance += descriptor.NavCurves[index].Length;
                }
                if (point.Kind == JunctionLanePointKind.ConflictStart && Math.Abs(sampleDistance - firstConflict) > .02)
                    throw new NavigationContractException($"Lane sample curve {point.Curve} does not match its first native crossing entrance.");
                if (point.Kind is JunctionLanePointKind.ChannelBoundary or JunctionLanePointKind.Section or JunctionLanePointKind.NativeDivergence
                    && !double.IsFinite(firstConflict))
                {
                    var verifiedLimit = ChannelLimit(descriptor, instance, approach.Index, path, layout.SectionDirection);
                    var crossing = FirstForwardSection(descriptor, path, layout.SectionPoint, layout.SectionDirection, verifiedLimit);
                    if (crossing is { } expected)
                    {
                        if (point.Kind != JunctionLanePointKind.Section
                            || Math.Abs(sampleDistance - DistanceAlong(path, expected.Curve, expected.Parameter)) > .03)
                            throw new NavigationContractException($"Bypass sample curve {point.Curve} did not use the first forward section at {expected.Curve}@{expected.Parameter:F4}.");
                    }
                    else if (verifiedLimit is null && point.Kind == JunctionLanePointKind.NativeDivergence)
                    {
                        VerifyForkDeparture(descriptor, layout, point, path);
                    }
                    else if (point.Kind != JunctionLanePointKind.ChannelBoundary || verifiedLimit is not { } boundary
                        || !IsInboundPoint(path, point.Curve, point.Parameter, boundary.Curve, boundary.Parameter)
                        || Math.Abs(sampleDistance - DistanceAlong(path, boundary.Curve, boundary.Parameter)) > .03)
                        throw new NavigationContractException($"Bypass sample curve {point.Curve} has neither a forward section nor a verified departure.");
                }
                var curve = descriptor.NavCurves[point.Curve];
                var t = point.Parameter;
                var start = Vector3.Transform(-Vector3.UnitZ, curve.StartRotation) * curve.Length;
                var end = Vector3.Transform(-Vector3.UnitZ, curve.EndRotation) * curve.Length;
                var position = Vector3.Lerp(curve.StartPosition, curve.EndPosition, t * t * (3 - 2 * t))
                    + t * (1 - t) * ((1 - t) * start - t * end);
                if (point.Kind == JunctionLanePointKind.Section
                    && Math.Abs(Vector3.Dot(position - layout.SectionPoint, layout.SectionDirection)) > .03f)
                    throw new NavigationContractException($"Lane sample curve {point.Curve} does not intersect the verified approach section.");
                var station = reference.Project(position).Along;
                var tangent = reference.Heading(station);
                offsets.Add(Vector3.Dot(position - reference.At(station), new(-tangent.Z, 0, tangent.X)));
                if (offsets.Count == 1 && (lane.Curve != point.Curve || Vector3.Distance(lane.Position, placement.ToWorld(position)) > .02))
                    throw new NavigationContractException($"Lane sample curve {point.Curve} does not match its reported position.");
            }
            double actual = offsets.Average();
            if (!double.IsFinite(actual) || actual < previous - .001 || Math.Abs(actual - lane.Lateral) > .001)
                throw new NavigationContractException("The lane layout is not ordered left to right on the shared native approach.");
            if (actual - previous < .00001)
                throw new NavigationContractException($"Lane sample curve {lane.Curve} has no distinguishable left-to-right position.");
            previous = actual;
        }

        if (!reportedMovements.SetEquals(NativeMovements(prefab, descriptor, placement, approach, instance)))
            throw new NavigationContractException("The points in the lane list do not cover all native movements from the approach.");

        double DistanceAlong(int[] path, int curve, float parameter)
            => path.TakeWhile(index => index != curve).Sum(index => descriptor.NavCurves[index].Length)
                + descriptor.NavCurves[curve].Length * parameter;
    }

    private static void VerifyForkDeparture(PrefabDescriptor descriptor, JunctionLaneLayout layout, JunctionLanePoint point, int[] path)
    {
        if (point.ForkCurve is not { } fork || fork < 0 || fork >= descriptor.NavCurves.Count)
            throw new NavigationContractException("Native divergence has no source fork curve.");
        var witnesses = layout.Lanes.SelectMany(lane => lane.Points).ToArray();
        var peers = witnesses.Where(witness => witness.Exit == point.Exit && witness.Kind != JunctionLanePointKind.ConflictStart);
        var conflicts = witnesses.Where(witness => witness.Exit != point.Exit && witness.Kind == JunctionLanePointKind.ConflictStart);
        var forkCurve = NativeCurve(descriptor, fork);
        var heading = forkCurve.EndTangent;
        heading.Y = 0;
        if (heading.LengthSquared() <= .000001f)
            throw new NavigationContractException($"Native divergence {fork} has no directed inlet.");
        heading = Vector3.Normalize(heading);
        var intersection = FirstForwardSection(descriptor, path, forkCurve.End, heading, null);
        if (intersection is not { } section || section.Curve != point.Curve && !(point.Curve == fork && point.Parameter == 1)
            || Vector3.DistanceSquared(NativeCurve(descriptor, section.Curve).Position(section.Parameter),
                NativeCurve(descriptor, point.Curve).Position(point.Parameter)) > .03f * .03f)
            throw new NavigationContractException($"Native divergence {fork} does not intersect the bypass entrance at its reported position.");
        foreach (var peer in peers)
        foreach (var conflict in conflicts)
        {
            var shared = peer.Path.Zip(conflict.Path).TakeWhile(pair => pair.First == pair.Second).Select(pair => pair.First).ToArray();
            int next = shared.Length;
            if (next > 0 && shared[^1] == fork && next < peer.Path.Count && next < conflict.Path.Count
                && !shared.Contains(conflict.BoundaryCurve)
                && descriptor.NavCurves[fork].NextLines.Contains(peer.Path[next])
                && descriptor.NavCurves[fork].NextLines.Contains(conflict.Path[next])
                && Vector3.DistanceSquared(descriptor.NavCurves[peer.Path[^1]].EndPosition,
                    descriptor.NavCurves[conflict.Path[^1]].EndPosition) >= .35f * .35f)
                return;
        }
        throw new NavigationContractException($"Native divergence {fork} does not separate the bypass outlet from a conflicting route.");
    }

    private static HashSet<(ulong Exit, string Path)> NativeMovements(Prefab prefab, PrefabDescriptor descriptor,
        PrefabPlacement placement, ApproachEvidence approach, InstanceEvidence instance)
    {
        var reachable = instance.ReachableByApproach[approach.Index];
        var predecessors = reachable.SelectMany(curve => descriptor.NavCurves[curve].NextLines
            .Select(next => (Next: next, Previous: curve))).ToLookup(edge => edge.Next, edge => edge.Previous);
        var results = new HashSet<(ulong, string)>();
        var path = new List<int>();
        var active = new HashSet<int>();
        for (int outlet = 0; outlet < placement.ControlNodes.Count; outlet++)
            foreach (int last in placement.ControlNodes[outlet].OutputLines.Where(reachable.Contains).Distinct())
                Trace(last, prefab.Nodes[outlet].Uid);
        return results;

        void Trace(int curve, ulong exit)
        {
            if (!active.Add(curve)) return;
            path.Add(curve);
            if (approach.Inputs.Contains(curve)) results.Add((exit, string.Join(',', Enumerable.Reverse(path))));
            foreach (int predecessor in predecessors[curve]) Trace(predecessor, exit);
            path.RemoveAt(path.Count - 1);
            active.Remove(curve);
        }
    }

    private static (int Curve, float Parameter)? ChannelLimit(PrefabDescriptor descriptor, InstanceEvidence instance,
        int approach, int[] path, Vector3 direction)
    {
        var root = Vector3.Transform(-Vector3.UnitZ, descriptor.NavCurves[path[0]].StartRotation);
        root.Y = 0;
        if (root.LengthSquared() > .000001f) direction = Vector3.Normalize(root);
        for (int i = 0; i < path.Length; i++)
        {
            int index = path[i];
            if (i > 0 && instance.ReachableByApproach.Where((_, owner) => owner != approach).Any(curves => curves.Contains(index)))
                return (index, 0);
            var curve = NativeCurve(descriptor, index);
            int samples = Math.Clamp((int)Math.Ceiling(descriptor.NavCurves[index].Length), 4, 256);
            for (int sample = 0; sample <= samples; sample++)
            {
                var tangent = curve.Tangent((float)sample / samples);
                tangent.Y = 0;
                if (tangent.LengthSquared() > .000001f && Vector3.Dot(Vector3.Normalize(tangent), direction) <= .5f)
                    return (index, (float)Math.Max(0, sample - 1) / samples);
            }
        }
        return null;
    }

    private static (int Curve, float Parameter)? FirstForwardSection(PrefabDescriptor descriptor, int[] path,
        Vector3 point, Vector3 direction, (int Curve, float Parameter)? departure)
    {
        foreach (int index in path)
        {
            var curve = NativeCurve(descriptor, index);
            float limit = departure is { } bound && bound.Curve == index ? bound.Parameter : 1;
            float Distance(float t) => Vector3.Dot(curve.Position(t) - point, direction);
            int count = Math.Clamp((int)Math.Ceiling(descriptor.NavCurves[index].Length * 12), 32, 8192);
            float before = Distance(0);
            if (Math.Abs(before) <= .001f && Vector3.Dot(curve.Tangent(0), direction) > .001f) return (index, 0);
            for (int step = 1; step <= count && limit > 0; step++)
            {
                float high = limit * step / count;
                float after = Distance(high);
                if (before <= 0 && after >= -.001f && after > before)
                {
                    float low = limit * (step - 1) / count;
                    for (int iteration = 0; iteration < 20; iteration++)
                    {
                        float middle = (high + low) / 2;
                        if (Distance(middle) < 0) low = middle;
                        else high = middle;
                    }
                    float t = (high + low) / 2;
                    if (Vector3.Dot(curve.Tangent(t), direction) > .001f) return (index, t);
                }
                before = after;
            }
            if (departure?.Curve == index) break;
        }
        return null;
    }

    private static NativeLaneCurve NativeCurve(PrefabDescriptor descriptor, int index)
    {
        var curve = descriptor.NavCurves[index];
        return new(index, curve.StartPosition, curve.EndPosition,
            Vector3.Transform(-Vector3.UnitZ, curve.StartRotation) * curve.Length,
            Vector3.Transform(-Vector3.UnitZ, curve.EndRotation) * curve.Length, [], []);
    }

    private sealed record InstanceEvidence(Prefab Prefab, PrefabDescriptor Descriptor, int Interfaces,
        ApproachEvidence[] Approaches, IReadOnlyList<Intersection> Conflicts, HashSet<int>[] ReachableByApproach);
    private sealed record ApproachEvidence(int Index, ulong Entry, int[] Inputs, ulong[] Exits, int[] ControlCurves,
        int[] CrossingCurves, int[] MarkedCurves);
    private sealed record LaneEvidence(string PrefabUid, string Approach, RankedLane[] Lanes);
    private sealed record RankedLane(int RankFromLeft, int Curve, double Lateral, ulong[] Exits, IReadOnlyList<JunctionLanePoint> Points);
    private sealed record PassageResult(string PrefabUid, string Resource, string Approach, string Exit, int[] InputCurves,
        int[] ControlCurves, int[] CrossingCurves, int[] MarkedCurves, string? Classification, string? Basis,
        string? Action, string? Selection, int? LaneCount, string? Failure)
    {
        public bool LaneOnly { get; init; }
        public string? NoActionReason { get; init; }
        public double? ConfirmedMeters { get; init; }
        public double? PassageMeters { get; init; }
        public bool? NativeContinuous { get; init; }
    }

    private sealed record Failure(string? PrefabUid, string? Resource, string? Approach, string? Exit, string Reason);

    internal sealed class AuditMap(SectorReadEvidence evidence) : TruckLib.ScsMap.Map
    {
        public HashSet<ulong> Filtered { get; } = [];

        protected override void OnSectorLoading(Sector sector, int index, int total) => evidence.Begin(sector.Coordinate);

        protected override bool PostProcessItem(MapItem item)
        {
            if (item is Road road)
            {
                road.Left.Terrain = null;
                road.Right.Terrain = null;
                return true;
            }
            if (item is Prefab prefab)
            {
                foreach (var node in prefab.PrefabNodes) node.Terrain = null;
                return true;
            }
            Filtered.Add(item.Uid);
            return false;
        }
    }
}
