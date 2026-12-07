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
    private SpeedLimitData? projectedLimits;
    private string? lastWarning;
    private string? cameraFrame;
    private readonly Dictionary<string, (double Along, CameraObservation Camera)> activeVisits = new(StringComparer.Ordinal);

    public NavDiagnosticSnapshot Process(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now)
        => Process(data, nearby, now, null);

    internal NavDiagnosticSnapshot Process(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now,
        (RouteComponent Path, int? Visit)? routeLocation)
    {
        if (!data.IsVehicleUsable || data.Vehicle is not { } vehicle)
        {
            planner?.ClearPlan();guidance?.Suspend("landmarks");
            return new(now, "等待有效的车辆数据；暂停或连接中断期间不预警。", data.RouteAvailability.ToString(), nearby.Cameras.Count, [], lastWarning, LatestFine: data.LatestFine, LatestCameraFine: data.LatestCameraFine,
                FineHistory: data.FineHistory, DroppedFineCount: data.DroppedFineCount)
                { DiagnosticState = "Waiting for valid vehicle data; warnings are suspended while paused or disconnected." };
        }
        var position = new Vector3((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z);
        if (!ReferenceEquals(previousMap, nearby.Map))
        {
            previousMap = nearby.Map;
            paths?.Dispose();
            paths = new RoadPathSource(nearby);
            projectedLimits = null;
        }
        if (!ReferenceEquals(projectedLimits, nearby.SpeedLimits))
        {
            projectedLimits = nearby.SpeedLimits;
            speedLimits = new SpeedLimitResolver(nearby.Data is null ? projectedLimits : projectedLimits.RequireProjection(), paths!);
        }
        bool hasRoute = data.RouteAvailability == RouteAvailability.Available;
        bool usableRoute = hasRoute || data.RouteAvailability == RouteAvailability.None;
        var candidates = new List<CameraCandidate>();
        var unknownCameras = new List<CameraCandidate>();
        var diagnostics = new List<CameraDiagnostic>();
        bool nativeCameras = nearby.CameraProjections is not null;
        var query = nearby.CameraProjections is { } index && usableRoute ? CameraRouteQuery.Build(index, paths!, data, routeLocation) : null;
        double? fixedAlong = null;
        string? fixedFrame = null;
        if (query is not null)
        {
            fixedAlong = progress.Update(data.SessionId, query.References, query.Along);
            double origin = fixedAlong.Value - query.Along;
            fixedFrame = $"camera:{data.SessionId}:{progress.Frame}";
            if (cameraFrame != fixedFrame) { activeVisits.Clear(); cameraFrame = fixedFrame; }
            var excluded = nearby.Cameras.Where(camera => camera.NonEnforcing).Select(camera => camera.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var target in query.Events)
            {
                var camera = target.Camera;
                if (excluded.Contains(camera.Id)) continue;
                double along = origin + target.Along;
                string id = FormattableString.Invariant($"{camera.Id}:visit:{progress.Frame}:{along:F3}");
                double distance = target.Along - query.Along;
                if (distance < 0) continue;
                activeVisits[id] = (along, camera);
                var speed = speedLimits!.ResolveCameraEvent(data, query, target);
                var approach = hasRoute ? CameraApproach.RouteAhead : CameraApproach.UnavoidableAhead;
                var direct = Vector3.Distance(position, target.ActionPoint.Position);
                candidates.Add(new(id, approach, direct, distance) { SpeedLimitKph = speed.Kph, ReferenceVisit = true });
                diagnostics.Add(new(camera.Id, camera.Hookup, direct, true,
                    FormattableString.Invariant($"Passage {target.Passage.Id} visit {target.Visit}; entry {target.Entry.Position}; action point {target.ActionPoint.Position}; station {target.ActionPoint.Along:F2} m."),
                    distance, camera.SourceDescriptor, camera.ModelVariant, camera.MetadataFingerprint, null, speed.Kph, speed.Reason));
            }
            foreach (var (id, tracked) in activeVisits.ToArray())
            {
                if (excluded.Contains(tracked.Camera.Id)) { activeVisits.Remove(id); continue; }
                if (tracked.Along >= fixedAlong.Value) continue;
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
                        query is null ? "Waiting for continuous route or camera projection" : "No camera entry on a permitted lane of the confirmed route",
                        SourceDescriptor: camera.SourceDescriptor, Variant: camera.ModelVariant, MetadataFingerprint: camera.MetadataFingerprint));
                continue;
            }
            var candidate = new CameraCandidate(camera.Id, CameraApproach.Unknown, directDistance);
            if (!camera.DirectionVerified && camera.ActivePartVerified)
                unknownCameras.Add(new(camera.Id, CameraApproach.UncalibratedNearby,
                    Vector3.Distance(position, camera.LocatorPosition)));
            string decision;
            if (!usableRoute) decision = $"Route data is missing or stale (SDK nodes={data.Route.Nodes.Count}, telemetry remaining={vehicle.NavigationDistanceRemainingMeters:F0} m)";
            else if (!camera.DirectionVerified) decision = "The monitoring position and direction are uncalibrated";
            else
            {
                candidate = paths!.MatchCamera(position, vehicle.ForwardDirection,
                    new(camera.Id, camera.MonitoredPosition, camera.TravelDirection), data.Route, data.RouteAvailability);
                decision = candidate.Approach switch
                {
                    CameraApproach.RouteAhead => candidate.RoadDistanceMeters.HasValue ? "Ahead on the route" :
                        "Ahead on the route (direct-distance fallback bounded by the known road length)",
                    CameraApproach.UnavoidableAhead => "Unavoidable on the current road",
                    CameraApproach.Behind => "Behind the vehicle",
                    _ => candidate.MatchFailure ?? "Direction or position match is ambiguous"
                };
            }
            var limit = camera.DirectionVerified ? speedLimits!.ResolveToCamera(data,new(camera.Id, camera.MonitoredPosition, camera.TravelDirection))
                : new SpeedLimitResult(null, "Camera direction is uncalibrated");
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
            string? frame = fixedFrame;
            if (!nativeCameras)
            {
                var path=paths!.GetPath(position,vehicle.ForwardDirection,data.Route,data.RouteAvailability);
                var local=matcher.ProjectDistance(position,vehicle.ForwardDirection,path);
                playerAlong=local is {} value?progress.Update(data.SessionId,path,value):null;
                frame=playerAlong is null?null:"camera:"+progress.Frame;
            }
            guidance.PublishLandmarks(nativeCameras ? warningSnapshot with { IsActive = warningSnapshot.IsActive && query is not null } : proximitySnapshot,
                plans,engine.PassedEncounters.Concat(uncalibrated.PassedEncounters).ToArray(),playerAlong,frame,nearby.Cameras,
                fixedReference:nativeCameras);
            lastWarning=guidance.LastQueued("landmarks")??lastWarning;
        }
        else
        {
        planner?.UpdatePlan(proximitySnapshot, plans, now);
        var warnings = engine.Update(warningSnapshot, now).Concat(uncalibrated.Update(proximitySnapshot, now));
        foreach (var warning in warnings)
        {
            lastWarning = $"{warning.CameraId} | {warning.StageDistanceMeters:F0} m stage | actual distance {warning.DistanceMeters:F0} m | {warning.DistanceKind}";
        }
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

    public void Reset()
    {
        engine.Reset();progress.Reset();activeVisits.Clear();cameraFrame=null;
        uncalibrated.Reset();
        planner?.ClearPlan();guidance?.Suspend("landmarks");
        previousMap = null;
        paths?.Dispose();paths = null;
        speedLimits = null;
        lastWarning = null;
    }
}
