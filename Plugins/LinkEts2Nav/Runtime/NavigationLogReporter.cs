using System.Numerics;
using ETS2LA.Logging;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>Logs transitions immediately and a heartbeat every 30 seconds, never every tick.</summary>
public sealed class NavigationLogReporter
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private readonly Action<string> info;
    private readonly Action<string> warning;
    private readonly HashSet<string> reportedLimitConflicts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> changes = new();
    private (string Session, double Limit)? currentLimit;
    private CurrentSpeedLimitDiagnostic? lastLimitComparison;
    private readonly Dictionary<string, (string Decision, bool Verified, int? Limit, string? Reason)> cameras = new();
    private string? state;
    private DateTimeOffset stateAt = DateTimeOffset.MinValue;
    private string? scan;
    private DateTimeOffset scanAt = DateTimeOffset.MinValue;
    private DateTimeOffset scanStartedAt = DateTimeOffset.MinValue;

    public NavigationLogReporter(Action<string>? info = null, Action<string>? warning = null)
    {
        this.info = info ?? (message => Logger.Info(Escape(message)));
        this.warning = warning ?? (message => Logger.Warn(Escape(message)));
    }

    private static string Escape(string text) => text.Replace("[", "[[").Replace("]", "]]");
    private static string Stamp(string message, DateTimeOffset now)
        => $"[LinkEts2Nav] [{now.UtcDateTime:HH:mm:ss} UTC] {message}";

    internal static void ReportFailure(string operation, Exception error)
        => Logger.Warn(Escape($"[LinkEts2Nav] {operation}: {error.Message}"));

    public void Event(string message, DateTimeOffset now) => info(Stamp(message, now));

    public void Change(string key, string message, DateTimeOffset now, bool isWarning = false)
    {
        string value = $"{isWarning}:{message}";
        if (changes.TryGetValue(key, out var previous) && previous == value) return;
        changes[key] = value;
        (isWarning ? warning : info)(Stamp(message, now));
    }

    public void Status(string message, DateTimeOffset now, bool isWarning = false, string? detail = null)
    {
        string value = $"{isWarning}:{message}";
        if (state == value && now - stateAt < Interval) return;
        state = value;
        stateAt = now;
        (isWarning ? warning : info)(Stamp("Status: " + message + (detail is null ? "" : "; " + detail), now));
    }

    public void ScanStarted(Vector3 position, DateTimeOffset now)
    {
        if (scanStartedAt != DateTimeOffset.MinValue && now - scanStartedAt < Interval) return;
        scanStartedAt = now;
        Event(FormattableString.Invariant($"Scanning nearby map: X={position.X:F1}, Z={position.Z:F1}, radius 1100 m."), now);
    }

    public void Scanned(NearbyMapSnapshot nearby, Vector3 position, TimeSpan elapsed, DateTimeOffset now)
    {
        string signature = string.Join(",", nearby.Sectors.Select(s => $"{s.X}/{s.Z}")) + ":"
            + string.Join(",", nearby.Cameras.Select(c => c.Id).Order(StringComparer.Ordinal)) + ":"
            + string.Join("|", nearby.Diagnostics);
        if (scan == signature && now - scanAt < Interval) return;
        scan = signature;
        scanAt = now;
        Event(FormattableString.Invariant($"Scan completed: {nearby.Sectors.Count} sectors, {nearby.Map.MapItems.Count} map items, {nearby.PrefabPaths.Count} junction connections, {nearby.Cameras.Count} nearby camera hookups in {elapsed.TotalMilliseconds:F0} ms; X={position.X:F1}, Z={position.Z:F1}."), now);
        foreach(var conflict in nearby.Diagnostics.Where(d=>d.StartsWith("Speed limit merge conflict: ",StringComparison.Ordinal)))
            if(reportedLimitConflicts.Add(conflict))warning(Stamp(conflict,now));
        var otherDiagnostics=nearby.Diagnostics.Where(d=>!d.StartsWith("Speed limit merge conflict: ",StringComparison.Ordinal)).ToArray();
        if (otherDiagnostics.Length > 0)
            warning(Stamp($"Scan recorded {otherDiagnostics.Length} resource diagnostics: {string.Join(" | ", otherDiagnostics.Take(3))}", now));
    }

    public void Report(NavDiagnosticSnapshot snapshot)
    {
        if(snapshot.TrafficLight is {} signal)
            Change("traffic-light",$"Traffic signal experiment: {signal.State}; group={signal.TargetId??"unknown"}; phase={signal.Phase?.ToString()??"unknown"}.",snapshot.UpdatedAt);
        Status(snapshot.DiagnosticState + " route=" + snapshot.RouteState, snapshot.UpdatedAt,
            detail: $"vehicle={snapshot.VehiclePosition ?? "unknown"}, nearby cameras={snapshot.CameraCount}.");
        // Waiting/paused snapshots are not evidence that previously observed cameras disappeared.
        if (snapshot.VehiclePosition is null) return;
        var present = new HashSet<string>(snapshot.Cameras.Select(c => c.Id), StringComparer.Ordinal);
        foreach (string id in cameras.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            Event($"Target left the current diagnostics list: {id}. This does not indicate that the vehicle passed its monitoring point.", snapshot.UpdatedAt);
            cameras.Remove(id);
        }
        foreach (var camera in snapshot.Cameras)
        {
            var current = (camera.Decision, camera.DirectionVerified, camera.SpeedLimitKph, camera.SpeedLimitReason);
            if (cameras.TryGetValue(camera.Id, out var previous) && previous == current) continue;
            string action = cameras.ContainsKey(camera.Id) ? "Target decision changed" : "Camera detected";
            cameras[camera.Id] = current;
            string roadDistance = camera.RoadDistanceMeters is { } distance ? $"{distance:F0} m" : "unknown";
            string limitText = camera.SpeedLimitKph is { } speed ? $", estimated limit={speed} km/h" : ", estimated limit=unknown";
            limitText += " (" + camera.SpeedLimitReason + ")";
            string routeBound = camera.RouteDistanceLowerBoundMeters is { } bound ? $", route length lower bound={bound:F0} m" : "";
            Event(FormattableString.Invariant($"{action}: {camera.Id}, hookup={camera.Hookup}, direct={camera.DistanceMeters:F0} m, by road={roadDistance}{routeBound}{limitText}, direction verified={camera.DirectionVerified}; {camera.Decision}; model={camera.SourceDescriptor}, variant={camera.Variant}."), snapshot.UpdatedAt);
        }
    }

    public void ReportLimitComparison(CurrentSpeedLimitDiagnostic? sample)
    {
        if(sample is null)return;
        var prior=lastLimitComparison;
        bool same=prior is not null&&prior.SessionId==sample.SessionId&&prior.ActualKph==sample.ActualKph
            &&prior.InferredKph==sample.InferredKph&&prior.Reason==sample.Reason;
        bool issue=sample.Failed||sample.Mismatch;
        if(same&&(!issue||sample.SampledAt-prior!.SampledAt<Interval&&
            Vector3.Distance(new((float)sample.X,(float)sample.Y,(float)sample.Z),
                new((float)prior.X,(float)prior.Y,(float)prior.Z))<100))return;
        lastLimitComparison=sample;
        if(!issue&&(prior is null||prior.SessionId!=sample.SessionId||!prior.Failed&&!prior.Mismatch))return;
        string status=sample.Failed?"inference failed":sample.Mismatch?"inferred and actual values differ":sample.ActualKph is null?"actual limit unavailable":"verification recovered";
        string actual=sample.ActualKph is { } a?a.ToString("F1",System.Globalization.CultureInfo.InvariantCulture):"unknown";
        string inferred=sample.InferredKph?.ToString(System.Globalization.CultureInfo.InvariantCulture)??"unknown";
        string message=FormattableString.Invariant($"Current speed limit: {status}. Inferred={inferred} km/h, actual={actual} km/h; reason={sample.Reason}; X={sample.X:F2}, Y={sample.Y:F2}, Z={sample.Z:F2}; heading={sample.HeadingTurns:F5} turns; session={sample.SessionId}; sampled at={sample.SampledAt:O}.");
        (issue?warning:info)(Stamp(message,sample.SampledAt));
    }

    public void ReportCurrentLimit(GameDataSnapshot data, DateTimeOffset now)
    {
        if (!data.CanPrepareMap(now) || data.Vehicle is not { CurrentSpeedLimitKph: { } speed } vehicle) return;
        var key = (data.SessionId, speed);
        if (currentLimit == key) return;
        currentLimit = key;
        Event(FormattableString.Invariant($"SDK current speed limit={speed:F1} km/h; X={vehicle.X:F1}, Y={vehicle.Y:F1}, Z={vehicle.Z:F1}; heading={vehicle.HeadingTurns:F5} turns; session={data.SessionId}"), now);
    }

    public void ReportFines(IReadOnlyList<FineObservation> observations, long droppedCount, DateTimeOffset now)
    {
        foreach (var fine in observations)
        {
            string currentSpeedLimit = fine.Vehicle.CurrentSpeedLimitKph is { } speedLimit ? $"{speedLimit:F1} km/h" : "unknown";
            string signal = fine.IsSignalCertain ? "fine flag toggled" : "fields changed; event count uncertain";
            Event(FormattableString.Invariant($"Observed fine: {fine.Offence}, amount={fine.Amount}, X={fine.Vehicle.X:F1}, Y={fine.Vehicle.Y:F1}, Z={fine.Vehicle.Z:F1}; heading={fine.Vehicle.HeadingTurns:F5} turns; speed={fine.Vehicle.SpeedMetersPerSecond * 3.6:F1} km/h; current limit={currentSpeedLimit}; sequence={fine.Sequence}, flag={fine.EventFlag}, signal={signal}; observed at={fine.ObservedAt:O}; position may include polling delay."), now);
        }
        if (droppedCount > 0)
            Change("dropped-fines", $"Fine observation queue overflowed: {droppedCount} unreported observations were dropped. Missing records do not rule out fines.", now, isWarning: true);
    }
    public void ResetTargets(string reason, DateTimeOffset now)
    {
        cameras.Clear();
        scan = null;
        scanStartedAt = DateTimeOffset.MinValue;
        Event(reason, now);
    }

    public void Triggered(CameraWarning alert, DateTimeOffset now)
        => Event(FormattableString.Invariant($"Warning triggered: {alert.CameraId}, kind={alert.Kind}, stage={alert.StageDistanceMeters:F0} m, distance={alert.DistanceMeters:F1} m, distance kind={alert.DistanceKind}, first confirmed within 200 m={alert.FirstConfirmedInside200Meters}; requesting warning audio playback."), now);
}
