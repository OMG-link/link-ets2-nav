using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LinkEts2Nav.Runtime;

public enum RouteAvailability { Unknown, None, Available, Invalid, Stale }

public sealed record VehicleSnapshot(
    double X, double Y, double Z, double HeadingTurns, double SpeedMetersPerSecond,
    double NavigationDistanceRemainingMeters, bool SdkActive, bool Paused,
    ulong SimulationTime, DateTimeOffset ReceivedAt)
{
    public double? CurrentSpeedLimitKph { get; init; }
    /// <summary>Horizontal world forward vector: SCS north=-Z, west=-X; heading is turns.</summary>
    public System.Numerics.Vector3 ForwardDirection => new(
        (float)-Math.Sin(HeadingTurns * Math.Tau), 0, (float)-Math.Cos(HeadingTurns * Math.Tau));

    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z)
        && double.IsFinite(HeadingTurns) && double.IsFinite(SpeedMetersPerSecond)
        && double.IsFinite(NavigationDistanceRemainingMeters);
}

public sealed record RouteNode(ulong Uid, float DistanceToEndMeters, float TimeToEndSeconds);

public sealed record RouteSnapshot(
    IReadOnlyList<RouteNode> Nodes, string Revision, RouteAvailability Availability,
    DateTimeOffset ReceivedAt, bool MayBeTruncated = false)
{
    // Parse establishes strictly decreasing SDK distances. Only the last node can be the goal.
    internal ulong? ConfirmedGoalUid =>
        Availability == RouteAvailability.Available && !MayBeTruncated && Nodes.Count > 0
        && Nodes[^1] is { Uid: not 0, DistanceToEndMeters: >= 0 and <= .01f } goal ? goal.Uid : null;

    public static RouteSnapshot Parse(IEnumerable<RouteNode> source, DateTimeOffset receivedAt)
    {
        var nodes = new List<RouteNode>();
        bool padding = false;int validCount=0;
        foreach (var node in source)
        {
            if (node.Uid == 0) { padding = true; continue; }
            // A nonzero node after zero padding signals an inconsistent shared-memory payload.
            if (padding || !float.IsFinite(node.DistanceToEndMeters) || node.DistanceToEndMeters < 0
                || !float.IsFinite(node.TimeToEndSeconds) || node.TimeToEndSeconds < 0)
                return new(Array.Empty<RouteNode>(), string.Empty, RouteAvailability.Invalid, receivedAt);
            validCount++;
            if(nodes.Count==0||node!=nodes[^1])nodes.Add(node);
        }
        if (nodes.Count == 0)
            return new(Array.Empty<RouteNode>(), string.Empty, RouteAvailability.None, receivedAt);
        var bytes = new byte[nodes.Count * sizeof(ulong)];
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (i > 0 && nodes[i - 1].DistanceToEndMeters <= node.DistanceToEndMeters)
                throw new InvalidRouteOrderException(i, nodes[i - 1], node);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong)), node.Uid);
        }
        return new(nodes.AsReadOnly(), Convert.ToHexString(SHA256.HashData(bytes)),
            RouteAvailability.Available, receivedAt, validCount >= 6000);
    }
}

internal sealed class InvalidRouteOrderException(int index, RouteNode previous, RouteNode current)
    : FormatException($"SDK navigation distances must strictly decrease. Normalized node indices {index - 1} and {index}: {previous.Uid:X16} ({previous.DistanceToEndMeters:R} m) -> {current.Uid:X16} ({current.DistanceToEndMeters:R} m).");

public enum FineObservationSignal { Toggle, PayloadChange }

/// <summary>Vehicle pose observed with a fine flag; not an exact offence location or camera identity.</summary>
public sealed record FineObservation(string Offence, ulong Amount, VehicleSnapshot Vehicle, DateTimeOffset ObservedAt)
{
    public bool IsSpeedCameraOffence => string.Equals(Offence, "speeding_camera", StringComparison.Ordinal);
    public bool EventFlag { get; init; }
    public long Sequence { get; init; }
    public FineObservationSignal Signal { get; init; }
    public bool IsSignalCertain => Signal == FineObservationSignal.Toggle;
}

public sealed record GameDataSnapshot(VehicleSnapshot? Vehicle, RouteSnapshot Route,
    RouteAvailability RouteAvailability, string SessionId, bool IsVehicleUsable, FineObservation? LatestFine = null,
    FineObservation? LatestCameraFine = null, IReadOnlyList<FineObservation>? FineHistory = null, long DroppedFineCount = 0)
{
    /// <summary>Stable navigation route and its current position pointer, captured atomically with the SDK route snapshot in Route.</summary>
    public NavigationRouteState NavigationRoute { get; init; } = NavigationRouteState.Empty;
    public PositionSignalStatus PositionSignal {get;init;}=PositionSignalStatus.None;
    public FerryUseObservation? FerryUse {get;init;}
    public VerifiedFerryArrival? FerryArrival {get;init;}
    public bool IsTransportPending {get;init;}
    public TrafficSignalSnapshot TrafficSignals {get;init;}=TrafficSignalSnapshot.Empty;

    /// <summary>Paused fresh placement can warm read-only map data, but never authorizes a warning.</summary>
    public bool CanPrepareMap(DateTimeOffset now) => !IsTransportPending && Vehicle is { SdkActive: true, IsFinite: true } pose
        && now >= pose.ReceivedAt && now - pose.ReceivedAt <= TimeSpan.FromSeconds(2)
        && (IsVehicleUsable || pose.Paused);
}

/// <summary>Copies event data into immutable snapshots; stale routes never mean no route.</summary>
public sealed class GameSnapshotStore
{
    private readonly object gate = new();
    private VehicleSnapshot? vehicle;
    private TrafficSignalSnapshot trafficSignals=TrafficSignalSnapshot.Empty;
    public void UpdateTrafficSignals(TrafficSignalSnapshot value){lock(gate)trafficSignals=value;}
    private DateTimeOffset lastVehicleProgress;
    private readonly PositionSignalTracker positionSignal=new();
    private readonly FineObservationTracker fines = new();
    private NavigationRouteState navigationRoute = NavigationRouteState.Empty;
    private RouteSnapshot route
    {
        get => navigationRoute.CurrentSnapshot;
        set => navigationRoute = navigationRoute.Clear(value); // A placement/session reset explicitly clears its geometry.
    }
    /// <summary>
    /// The first available route, confirmed clear, or new stable route geometry. Called outside the
    /// store lock. Consumers can compare the payload's geometry and continuity generations.
    /// </summary>
    public event Action<NavigationRouteState>? RouteChanged;
    private long session;
    private DateTimeOffset? zeroNavigationSince;
    private int zeroNavigationSamples;
    private bool routeClearedByTelemetry;
    private readonly string instanceId = Guid.NewGuid().ToString("N");

    private readonly FerryObservationTracker ferryEvents=new();
    private readonly FerryObservationTracker trainEvents=new(TransportKind.Train);
    private LinkEts2Nav.Map.FerryTravelExpectation? ferryExpectation;
    private sealed record PendingFerryMove(VehicleSnapshot Departure, DateTimeOffset Started,
        LinkEts2Nav.Map.FerryTravelExpectation Expected, bool ResetSessionOnTimeout);
    private PendingFerryMove? pendingFerry;
    private VerifiedFerryArrival? ferryArrival;
    private readonly Dictionary<TransportKind, long> handledTransportEvents = [];
    public static readonly TimeSpan FerryEvidenceWait=TimeSpan.FromSeconds(1);
    public void ExpectFerry(LinkEts2Nav.Map.FerryTravelExpectation? expectation)
    {lock(gate)if(pendingFerry is null)ferryExpectation=expectation;}

    internal void ResetMapState()
    {
        lock (gate)
        {
            route = new([], string.Empty, RouteAvailability.Unknown, default);
            zeroNavigationSince = null;
            zeroNavigationSamples = 0;
            routeClearedByTelemetry = false;
            trafficSignals = TrafficSignalSnapshot.Empty;
            pendingFerry = null;
            ferryExpectation = null;
            ferryArrival = null;
            ferryEvents.Reset();trainEvents.Reset();
        }
    }

    public void UpdateVehicle(VehicleSnapshot next,FerryTelemetrySample? ferry=null,FerryTelemetrySample? train=null)
    {
        lock (gate)
        {
            if(ferry is not null)ferryEvents.Observe(ferry,next.ReceivedAt);
            if(train is not null)trainEvents.Observe(train,next.ReceivedAt);
            if (vehicle is null || next.SimulationTime != vehicle.SimulationTime
                || next.SdkActive != vehicle.SdkActive || next.Paused != vehicle.Paused)
                lastVehicleProgress = next.ReceivedAt;
            if ((pendingFerry?.Departure??vehicle) is { } previous)
            {
                double seconds = Math.Max(0, (next.ReceivedAt - previous.ReceivedAt).TotalSeconds);
                double distance = Math.Sqrt(Math.Pow(next.X - previous.X, 2) + Math.Pow(next.Y - previous.Y, 2)
                    + Math.Pow(next.Z - previous.Z, 2));
                bool identityChanged=next.SdkActive!=previous.SdkActive||next.SimulationTime<previous.SimulationTime;
                bool jumped=distance>Math.Max(200,Math.Abs(previous.SpeedMetersPerSecond)*seconds+100);
                FerryUseObservation? verified=null;
                var expected=pendingFerry?.Expected??ferryExpectation;
                // The native terminals can be closer than the generic position-jump threshold.
                bool plannedLanding = !identityChanged && next.SdkActive
                    && expected is not null && expected.AtDeparture(previous)
                    && !expected.AtArrival(previous) && expected.AtArrival(next);
                if(plannedLanding)
                {
                    var evidence=expected!.Leg.Source.Train?trainEvents.Latest:ferryEvents.Latest;
                    if(evidence is not null&&evidence.Sequence>handledTransportEvents.GetValueOrDefault(evidence.Kind)
                        &&expected!.Leg.Matches(evidence.SourceId,evidence.TargetId)
                        &&evidence.ObservedAt>=expected.EnteredAt&&next.ReceivedAt>=evidence.ObservedAt
                        &&next.ReceivedAt-evidence.ObservedAt<=TimeSpan.FromMinutes(2))verified=evidence;
                    if(verified is null)
                    {
                        pendingFerry ??= new(previous, next.ReceivedAt, expected!, jumped);
                        if(next.ReceivedAt-pendingFerry.Started<FerryEvidenceWait)
                        {
                            positionSignal.Update(vehicle,next);vehicle=next;
                            return; // Placement-dependent guidance is suspended until proof or the one-second deadline.
                        }
                    }
                }
                bool expiredJump = plannedLanding && verified is null && pendingFerry?.ResetSessionOnTimeout == true;
                if (identityChanged || jumped || verified is not null || expiredJump)
                {
                    string oldSession=$"{instanceId}:{session}";session++;
                    ferryArrival=verified is not null?new(verified.SourceId,verified.TargetId,
                        verified.Sequence,oldSession,$"{instanceId}:{session}",next.ReceivedAt) { Kind = verified.Kind } : null;
                    if(verified is not null)handledTransportEvents[verified.Kind]=verified.Sequence;
                    else route=new(Array.Empty<RouteNode>(),string.Empty,RouteAvailability.Unknown,default);
                    pendingFerry=null;ferryExpectation=null;
                    trafficSignals=TrafficSignalSnapshot.Empty;
                    zeroNavigationSince=null;zeroNavigationSamples=0;routeClearedByTelemetry=false;fines.ResetSession();positionSignal.Reset();
                    if(identityChanged){ferryEvents.Reset();trainEvents.Reset();}
                }
                else if(pendingFerry is not null)
                {
                    // A short move without matching evidence can retain the driving session.
                    pendingFerry = null;
                    if (plannedLanding) ferryExpectation = null;
                }
            }
            if (next.SdkActive && !next.Paused && next.IsFinite && next.NavigationDistanceRemainingMeters == 0)
            {
                zeroNavigationSince ??= next.ReceivedAt;
                if (vehicle is null || next.SimulationTime != vehicle.SimulationTime) zeroNavigationSamples++;
            }
            else { zeroNavigationSince = null; zeroNavigationSamples = 0; }
            if (next is { SdkActive:true, Paused:false, IsFinite:true, NavigationDistanceRemainingMeters:>0 })
                routeClearedByTelemetry = false;
            positionSignal.Update(vehicle,next);
            vehicle = next;
        }
    }

    public void UpdateRoute(RouteSnapshot next)
    {
        NavigationRouteState changed;
        long generation;
        lock (gate)
        {
            generation = navigationRoute.GeometryGeneration;
            // Route and vehicle callbacks can arrive a few milliseconds out of timestamp order.
            var observedAt = vehicle is {} pose && pose.ReceivedAt > next.ReceivedAt ? pose.ReceivedAt : next.ReceivedAt;
            navigationRoute = navigationRoute.Accept(next, EffectiveRouteAvailability(next, observedAt, VehicleUsable(observedAt)));
            changed = navigationRoute;
        }
        if (changed.GeometryGeneration != generation) RouteChanged?.Invoke(changed);
    }

    public void ObserveFine(bool fined, string offence, ulong amount, DateTimeOffset observedAt)
    {
        lock (gate)
        {
            bool usablePose = vehicle is { SdkActive: true, Paused: false, IsFinite: true }
                && IsFresh(vehicle.ReceivedAt, observedAt, TimeSpan.FromSeconds(2))
                && IsFresh(lastVehicleProgress, observedAt, TimeSpan.FromSeconds(2));
            fines.Observe(fined, offence, amount, usablePose ? vehicle : null, observedAt);
        }
    }

    /// <summary>Returns committed observations once; session changes do not erase this pending log queue.</summary>
    public IReadOnlyList<FineObservation> DrainFines()
    {
        lock (gate) return fines.Drain();
    }

    public GameDataSnapshot Capture(DateTimeOffset now)
    {
        NavigationRouteState? changed = null;
        GameDataSnapshot snapshot;
        lock (gate)
        {
            if(pendingFerry is {} pending&&now-pending.Started>=FerryEvidenceWait)
            {
                pendingFerry = null;
                ferryExpectation = null;
                // Expiry of a short candidate leaves the driving session in place.
                if (pending.ResetSessionOnTimeout)
                {
                    session++;ferryArrival=null;
                    trafficSignals=TrafficSignalSnapshot.Empty;
                    zeroNavigationSince=null;zeroNavigationSamples=0;routeClearedByTelemetry=false;fines.ResetSession();
                    route=new(Array.Empty<RouteNode>(),string.Empty,RouteAvailability.Unknown,default);
                    positionSignal.Reset();if(vehicle is {} current)positionSignal.Update(null,current);
                }
            }
            bool usable = VehicleUsable(now);
            var availability = EffectiveRouteAvailability(route, now, usable);
            long generation = navigationRoute.GeometryGeneration;
            navigationRoute = navigationRoute.Accept(route, availability);
            if (navigationRoute.GeometryGeneration != generation) changed = navigationRoute;
            snapshot = new(vehicle, route, availability, $"{instanceId}:{session}", usable,
                fines.Latest, fines.LatestCamera, fines.GetHistory(), fines.DroppedCount)
                {NavigationRoute=navigationRoute,PositionSignal=positionSignal.Capture(now),FerryUse=ferryEvents.Latest,FerryArrival=ferryArrival,IsTransportPending=pendingFerry is not null,TrafficSignals=trafficSignals};
        }
        if (changed is not null) RouteChanged?.Invoke(changed);
        return snapshot;
    }
    private bool VehicleUsable(DateTimeOffset now) =>
        pendingFerry is null && vehicle is { SdkActive: true, Paused: false, IsFinite: true }
        && IsFresh(vehicle.ReceivedAt, now, TimeSpan.FromSeconds(2))
        && IsFresh(lastVehicleProgress, now, TimeSpan.FromSeconds(2));

    private RouteAvailability EffectiveRouteAvailability(RouteSnapshot raw, DateTimeOffset now, bool usable)
    {
        if (raw.Availability != RouteAvailability.Unknown && !IsFresh(raw.ReceivedAt, now, TimeSpan.FromSeconds(3)))
            return RouteAvailability.Stale;
        if (pendingFerry is not null && raw.Availability == RouteAvailability.None)
            return RouteAvailability.Invalid;
        if (raw.Availability == RouteAvailability.Available && routeClearedByTelemetry) return RouteAvailability.None;
        // Pausing or a frozen pose cannot turn the same missing node list into a confirmed clear.
        if (raw.Availability == RouteAvailability.None
            && vehicle is { SdkActive:true, IsFinite:true, NavigationDistanceRemainingMeters:>1 })
            return RouteAvailability.Invalid;
        if (usable && raw.Availability == RouteAvailability.Available && vehicle!.NavigationDistanceRemainingMeters <= 0)
        {
            // The mmap can keep its last nodes after GPS is cleared. Wait for sustained, advancing zero telemetry.
            bool cleared = zeroNavigationSamples >= 3 && zeroNavigationSince is {} since
                && now >= since && now - since >= TimeSpan.FromSeconds(1);
            if (cleared) routeClearedByTelemetry = true;
            return cleared ? RouteAvailability.None : RouteAvailability.Invalid;
        }
        return raw.Availability;
    }

    private static bool IsFresh(DateTimeOffset received, DateTimeOffset now, TimeSpan maxAge)
        => now >= received && now - received <= maxAge;
}
