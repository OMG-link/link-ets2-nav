using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Runtime;

/// <summary>Connects immutable game samples to geometry matching and the pure warning policy.</summary>
public sealed class WarningPipeline(IWarningPlanner? planner = null,GuidanceCoordinator? guidance=null)
{
    private readonly CameraWarningEngine engine = new();
    private readonly LinkEts2Nav.Core.Guidance.RouteProgressTracker progress=new();
    private readonly DirectedPathMatcher matcher=new();
    private readonly CameraWarningEngine uncalibrated = new(kind: CameraWarningKind.UncalibratedProximity);
    private TruckLib.ScsMap.Map? previousMap;
    private RoadPathSource? paths;
    private SpeedLimitResolver? speedLimits;
    private RoadPathSource? limitPaths;
    private SpeedLimitData? projectedLimits;
    private string? lastWarning;
    private string? cameraFrame;
    private string? routeScope;
    private long routeGeneration = -1;
    private sealed class CachedCameras
    {
        internal CameraProjectionIndex? Index;
        internal CameraRouteStructure? Structure;
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<RouteReferenceStructure, CachedCameras> cameraStructures = new();
    internal int StructureBuildCount { get; private set; }
    internal CameraRouteQuery? CurrentQuery { get; private set; }
    private readonly Dictionary<string, (double Along, CameraObservation Camera, long Visit, long Passage)> activeVisits = new(StringComparer.Ordinal);

    // Compatibility entry point for diagnostics using pre-association recordings.
    public NavDiagnosticSnapshot Process(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now)
    {
        if (data.IsVehicleUsable && !ReferenceEquals(previousMap, nearby.Map))
        {
            previousMap = nearby.Map;
            paths?.Dispose();
            paths = new RoadPathSource(nearby);
        }
        return ProcessCore(data, nearby, now, paths, null, 0, null, data.NavigationRoute, legacyEntry: true);
    }

    internal NavDiagnosticSnapshot Collect(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now,
        RoadPathSource? source, RouteReferenceProjection? player, double origin, string? frame, NavigationRouteState route)
        => ProcessCore(data, nearby, now, source, player, origin, frame, route, legacyEntry: false);

    private NavDiagnosticSnapshot ProcessCore(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now,
        RoadPathSource? source, RouteReferenceProjection? player, double origin, string? frame, NavigationRouteState route, bool legacyEntry)
    {
        CurrentQuery = null;
        if (!data.IsVehicleUsable || data.Vehicle is not { } vehicle)
        {
            planner?.ClearPlan();guidance?.Suspend("landmarks");
            return new(now, "等待有效的车辆数据；暂停或连接中断期间不预警。", data.RouteAvailability.ToString(), nearby.Cameras.Count, [], lastWarning, LatestFine: data.LatestFine, LatestCameraFine: data.LatestCameraFine,
                FineHistory: data.FineHistory, DroppedFineCount: data.DroppedFineCount)
                { DiagnosticState = "Waiting for valid vehicle data; warnings are suspended while paused or disconnected." };
        }
        var position = new Vector3((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z);
        if (!ReferenceEquals(limitPaths, source) || !ReferenceEquals(projectedLimits, nearby.SpeedLimits))
        {
            limitPaths = source;
            projectedLimits = nearby.SpeedLimits;
            speedLimits = source is null ? null : new SpeedLimitResolver(
                nearby.Data is null ? projectedLimits : projectedLimits.RequireProjection(), source);
        }
        bool hasRoute = data.RouteAvailability == RouteAvailability.Available;
        bool usableRoute = hasRoute || data.RouteAvailability == RouteAvailability.None;
        var candidates = new List<CameraCandidate>();
        var unknownCameras = new List<CameraCandidate>();
        var diagnostics = new List<CameraDiagnostic>();
        bool nativeCameras = nearby.CameraProjections is not null;
        CameraRouteQuery? query = null;
        if (nearby.CameraProjections is { } index && player is { } projected && usableRoute)
        {
            var cached = cameraStructures.GetOrCreateValue(projected.Structure);
            if (!ReferenceEquals(cached.Index, index))
            {
                StructureBuildCount++;
                cached.Structure = new(index, projected.Structure, cached.Structure);
                cached.Index = index;
            }
            query = cached.Structure!.From(projected);
        }
        CurrentQuery = query;
        double? fixedAlong = player is null ? null : origin + player.Along;
        string? fixedFrame = frame;
        string scope = hasRoute ? "route" : "unavoidable";
        if (nativeCameras && usableRoute && (routeScope != scope || !hasRoute && frame is not null && cameraFrame != frame))
        {
            if (routeScope is not null) guidance?.ClearLandmarks();
            activeVisits.Clear();
            routeScope = scope;
        }
        if (frame is not null) cameraFrame = frame;
        if (query is not null)
        {
            var shared = player!;
            long currentVisit = VisitOrdinal(shared.Structure, shared.Visit, route.FirstNodeOrdinal);
            if (hasRoute && routeGeneration != route.ContinuityGeneration)
            {
                var retained = shared.PassageIds.ToHashSet();
                foreach (var id in activeVisits.Where(pair => !retained.Contains(pair.Value.Passage)).Select(pair => pair.Key).ToArray())
                    activeVisits.Remove(id);
                routeGeneration = route.ContinuityGeneration;
            }
            var excluded = nearby.Cameras.Where(camera => camera.NonEnforcing).Select(camera => camera.Id).ToHashSet(StringComparer.Ordinal);
            var visible = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in query.Events)
            {
                var camera = target.Camera;
                if (excluded.Contains(camera.Id)) continue;
                double along = origin + target.Along;
                long visitOrdinal = VisitOrdinal(shared.Structure, target.Visit, route.FirstNodeOrdinal);
                long passageId = shared.PassageIds[target.Visit];
                string id = FormattableString.Invariant($"{camera.Id}:visit:{scope}:{passageId}");
                double distance = target.Along - query.Along;
                visible.Add(id);
                if (distance < 0 && !activeVisits.ContainsKey(id)) continue;
                activeVisits[id] = (along, camera, visitOrdinal, passageId);
                var speed = distance >= 0 ? speedLimits!.ResolveCameraEvent(data, shared, target) : new(null, "已越过测速探头动作点。");
                var approach = hasRoute ? CameraApproach.RouteAhead : CameraApproach.UnavoidableAhead;
                var direct = Vector3.Distance(position, target.ActionPoint.Position);
                candidates.Add(new(id, distance < 0 ? CameraApproach.Behind : approach, direct, distance) { SpeedLimitKph = speed.Kph, ReferenceVisit = true });
                diagnostics.Add(new(camera.Id, camera.Hookup, direct, true,
                    FormattableString.Invariant($"地图组件 {target.Passage.Id} 的通过位置为 {target.Visit}，入球点 {target.Entry.Position}，探头动作点 {target.ActionPoint.Position}，段内里程 {target.ActionPoint.Along:F2} 米。"),
                    distance, camera.SourceDescriptor, camera.ModelVariant, camera.MetadataFingerprint, null, speed.Kph, speed.Reason)
                    { PassageId = target.Passage.Id, VisitId = id, Visit = target.Visit, ActionPoint = target.ActionPoint.Position, ReferenceAlongMeters = along });
            }
            foreach (var (id, tracked) in activeVisits.ToArray())
            {
                if (excluded.Contains(tracked.Camera.Id)) { activeVisits.Remove(id); continue; }
                if (tracked.Along >= fixedAlong!.Value || !visible.Contains(id) && tracked.Visit >= currentVisit) continue;
                if (!visible.Contains(id))
                    candidates.Add(new(id, CameraApproach.Behind, 0, tracked.Along - fixedAlong.Value) { ReferenceVisit = true });
                activeVisits.Remove(id);
            }
        }
        foreach (var camera in nearby.Cameras)
        {
            double directDistance = Vector3.Distance(position, camera.MonitoredPosition);
            if (camera.NonEnforcing)
            {
                diagnostics.Add(new(camera.Id, camera.Hookup, directDistance, false,
                    "Warning suppressed by the matching non-enforcing profile: " + camera.NonEnforcingEvidence,
                    SourceDescriptor: camera.SourceDescriptor, Variant: camera.ModelVariant,
                    MetadataFingerprint: camera.MetadataFingerprint, SpeedLimitReason: "Configured as non-enforcing"));
                continue;
            }
            if (nativeCameras)
            {
                if (!diagnostics.Any(result => result.Id == camera.Id))
                    diagnostics.Add(new(camera.Id, camera.Hookup, directDistance, camera.DirectionVerified,
                        query is null ? "等待连续路线或当前测速探头投影。" : query.ConfirmedVisitEnd < query.Path.Count
                            ? $"连续确认到第 {query.ConfirmedVisitEnd} 段，等待后续测速探头投影。"
                            : "已确认的路线内没有命中该探头的可行车道。",
                        SourceDescriptor: camera.SourceDescriptor, Variant: camera.ModelVariant, MetadataFingerprint: camera.MetadataFingerprint));
                continue;
            }
            var candidate = new CameraCandidate(camera.Id, CameraApproach.Unknown, directDistance);
            if (!camera.DirectionVerified && camera.ActivePartVerified)
                unknownCameras.Add(new(camera.Id, CameraApproach.UncalibratedNearby,
                    Vector3.Distance(position, camera.LocatorPosition)));
            string decision;
            var limit = new SpeedLimitResult(null, "等待测速探头动作点或限速资料。");
            var monitor = new MonitoredCamera(camera.Id, camera.MonitoredPosition, camera.TravelDirection);
            if (!usableRoute) decision = $"Route data is missing or stale (SDK nodes={data.Route.Nodes.Count}, telemetry remaining={vehicle.NavigationDistanceRemainingMeters:F0} m)";
            else if (!camera.DirectionVerified) decision = "The monitoring position and direction are uncalibrated";
            else if (source is null || !legacyEntry && player is null) decision = "等待确认车辆所在的路线段。";
            else
            {
                if (legacyEntry)
                {
                    candidate = source.MatchCamera(position, vehicle.ForwardDirection, monitor, data.Route, data.RouteAvailability);
                    limit = speedLimits!.ResolveToCamera(data, monitor);
                }
                else if (player is { } placement && matcher.LocateVisit(monitor.MonitoringPosition, monitor.TravelDirection,
                    placement.Structure.Route) is int monitorVisit && placement.Structure.Project(monitorVisit, monitor.MonitoringPosition) is { } action)
                {
                    double distance = action.Along - placement.Along;
                    candidate = candidate with { Approach = distance <= 0 ? CameraApproach.Behind
                        : hasRoute ? CameraApproach.RouteAhead : CameraApproach.UnavoidableAhead, RoadDistanceMeters = distance };
                    if (distance > 0)
                    {
                        var sharedPath = placement.Structure.Route;
                        var crossing = new CameraCrossing(action.Point, action.SegmentAlong, action.Segment, action.Fraction);
                        var target = new CameraRouteEvent(monitorVisit, sharedPath[monitorVisit], camera, crossing, CameraActionPoint.AtEntry(crossing), action.Along);
                        limit = speedLimits!.ResolveCameraEvent(data, placement, target);
                    }
                }
                decision = candidate.Approach switch
                {
                    CameraApproach.RouteAhead => candidate.RoadDistanceMeters.HasValue ? "Ahead on the route" :
                        "Ahead on the route (direct-distance fallback bounded by the known road length)",
                    CameraApproach.UnavoidableAhead => "Unavoidable on the current road",
                    CameraApproach.Behind => "Behind the vehicle",
                    _ => candidate.MatchFailure ?? "Direction or position match is ambiguous"
                };
            }
            candidate = candidate with { SpeedLimitKph = limit.Kph };
            candidates.Add(candidate);
            diagnostics.Add(new(camera.Id, camera.Hookup, directDistance, camera.DirectionVerified, decision,
                candidate.RoadDistanceMeters, camera.SourceDescriptor, camera.ModelVariant, camera.MetadataFingerprint, candidate.RouteDistanceLowerBoundMeters, limit.Kph, limit.Reason));
        }
        // Raw pose age, not processing time, controls whether alerts may fire.
        var warningSnapshot = new WarningSnapshot(data.SessionId, data.Route.Revision, hasRoute,
            usableRoute && vehicle.SpeedMetersPerSecond >= 0, vehicle.ReceivedAt, candidates);
        var proximitySnapshot = new WarningSnapshot(data.SessionId, data.Route.Revision, false,
            vehicle.SpeedMetersPerSecond >= 0, vehicle.ReceivedAt, unknownCameras);
        // Proximity notices do not assert route membership or a measured traffic direction.
        var plans = engine.GetPlans(warningSnapshot, now)
            .Concat(uncalibrated.GetPlans(proximitySnapshot, now)).ToArray();
        if(guidance is not null)
        {
            double? playerAlong = fixedAlong;
            string? playbackFrame = fixedFrame;
            if (!nativeCameras && legacyEntry && source is not null)
            {
                var path=source.GetPath(position,vehicle.ForwardDirection,data.Route,data.RouteAvailability);
                var local=matcher.ProjectDistance(position,vehicle.ForwardDirection,path);
                playerAlong=local is {} value?progress.Update(data.SessionId,path,value):null;
                playbackFrame=playerAlong is null?null:"camera:"+progress.Frame;
            }
            guidance.PublishLandmarks(nativeCameras ? warningSnapshot with { IsActive = warningSnapshot.IsActive && query is not null } : proximitySnapshot,
                plans,engine.PassedEncounters.Concat(uncalibrated.PassedEncounters).ToArray(),playerAlong,playbackFrame,nearby.Cameras,
                fixedReference:nativeCameras);
            lastWarning=guidance.LastQueued("landmarks")??lastWarning;
        }
        else
        {
            planner?.UpdatePlan(proximitySnapshot, plans, now);
            var warnings = engine.Update(warningSnapshot, now).Concat(uncalibrated.Update(proximitySnapshot, now));
            foreach (var warning in warnings)
                lastWarning = $"{warning.CameraId} | {warning.StageDistanceMeters:F0} m stage | actual distance {warning.DistanceMeters:F0} m | {warning.DistanceKind}";
        }
        PlayerStatus state = nativeCameras
            ? query is null ? new("等待连续路线与测速探头投影。", "Waiting for a continuous route and camera projections.")
                : new("测速预警按已确认路线运行。", "Camera warnings use the confirmed route.")
            : nearby.Cameras.Count > 0 && nearby.Cameras.All(c => c.NonEnforcing)
            ? new("附近探头识别运行中；当前目标均按配置暂记不测速，不播报预警。", "Nearby camera detection active; all targets are configured as non-enforcing.")
            : nearby.Cameras.Any(c => c.DirectionVerified)
            ? new("预警运行中；已校准目标按路线预警，未校准目标仅作500米接近提醒。", "Warnings active; calibrated cameras use route matching, uncalibrated cameras use 500 m approach alerts.")
            : new("附近探头识别运行中；未校准目标仅作500米接近提醒。", "Nearby camera detection active; uncalibrated cameras use 500 m approach alerts.");
        string detail = nearby.Diagnostics.Count > 0 ? " " + nearby.Diagnostics[0] : "";
        return new(now, state.Text, data.RouteAvailability.ToString(), nearby.Cameras.Count,
            diagnostics.OrderBy(d => d.DistanceMeters).Take(30).ToArray(), lastWarning,
            FormattableString.Invariant($"{vehicle.X:F1}, {vehicle.Y:F1}, {vehicle.Z:F1}"), data.LatestFine, data.LatestCameraFine, data.FineHistory, data.DroppedFineCount)
            { DiagnosticState = state.Diagnostic + detail };
    }

    private static long VisitOrdinal(RouteReferenceStructure structure, int visit, long firstNodeOrdinal)
    {
        if (structure.Route is RouteComponent sdk)
            return firstNodeOrdinal + sdk.SourceNodeRanges[visit].Start;
        return structure.UnavoidableVisits![visit];
    }

    public void Reset()
    {
        engine.Reset();progress.Reset();activeVisits.Clear();cameraFrame=null;routeScope=null;
        cameraStructures.Clear();limitPaths=null;projectedLimits=null;routeGeneration=-1;
        uncalibrated.Reset();
        planner?.ClearPlan();guidance?.Suspend("landmarks");
        previousMap = null;
        paths?.Dispose();paths = null;
        speedLimits = null;
        lastWarning = null;
    }
}
