using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

public sealed class TrafficLightReminderOptions
{
    public bool Enabled {get;init;}=true;
    public static TrafficLightReminderOptions Load(string hostDirectory)
    {
        string file=Path.Combine(hostDirectory,"Settings","LinkEts2Nav.TrafficSignals.json");
        if(!File.Exists(file))return new();
        if(new FileInfo(file).Length>65536)throw new InvalidDataException("Traffic signal settings are too large.");
        return JsonSerializer.Deserialize<TrafficLightReminderOptions>(File.ReadAllText(file),new JsonSerializerOptions
        {PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow})
            ??throw new InvalidDataException("Traffic signal settings are empty.");
    }
}

public sealed record TrafficLightDiagnostic(string State,string? TargetId=null,SignalPhase? Phase=null,
    float? Remaining=null,double? StopDistance=null,bool ClockVerified=false,bool Queued=false);
public sealed record TrafficSignalSelection(TrafficSignalControl Control,TrafficSignalObservation Signal,DateTimeOffset ReceivedAt,double StopDistance);

/// <summary>Matches a controlled PPD curve to its real SDK lamp, never the nearest arbitrary traffic light.</summary>
public sealed class TrafficSignalBinder
{
    public const float MaximumWaitingDistance=25;
    private TruckLib.ScsMap.Map? previousMap;
    private RoadPathSource? paths;
    private IReadOnlyList<DirectedRoad>? previousPaths;
    private NativeLaneGraph? throughTraffic;

    internal void Reset()
    {
        paths?.Dispose();
        paths = null;
        previousMap = null;
        previousPaths = null;
        throughTraffic = null;
    }

    public TrafficSignalSelection? Match(GameDataSnapshot game,NearbyMapSnapshot nearby,NavigationDiagnostic navigation,out string reason)
    {
        reason="Waiting for a unique controlled lane before the stop line";
        if(game.Vehicle is not {} vehicle)return null;
        var position=new Vector3((float)vehicle.X,(float)vehicle.Y,(float)vehicle.Z);
        bool routed=game.RouteAvailability==RouteAvailability.Available;
        if(!routed&&game.RouteAvailability!=RouteAvailability.None){reason="Route state is ambiguous";return null;}
        if(!routed)PrepareUnroutedApproach(nearby);
        var selected=routed?navigation.LaneRoute?.Sections.Select(s=>s.Path).ToArray()??[]:
            throughTraffic!.Edges.SelectMany(p=>p.LanePaths).ToArray();
        (PrefabLanePath Path,TrafficSignalControl Control,double? Distance)[] Waiting(IEnumerable<PrefabLanePath> lanes)
            =>lanes.Select(path=>(Path:path,Control:First(path,nearby.TrafficSignals)))
            .Where(p=>p.Control is not null).Select(p=>(p.Path,Control:p.Control!,Distance:WaitingDistance(p.Control!,position,vehicle.ForwardDirection)))
            .Where(p=>p.Distance is not null).OrderBy(p=>p.Distance).ToArray();
        var candidates=Waiting(selected);
        if(candidates.Length==0&&routed&&navigation.LaneRoute is {} route)
            candidates=Waiting(ParallelApproaches(route,nearby));
        if(candidates.Length==0)return null;
        var closest=candidates[0];
        // Selected navigation curves may span several future intersections. Only the nearest stop applies.
        if(candidates.Any(c=>c.Control.Id!=closest.Control.Id&&Math.Abs(c.Distance!.Value-closest.Distance!.Value)<1))
        {reason="The stop line has an ambiguous signal group";return null;}
        if(!routed)
        {
            var approach=paths!.GetPath(position,vehicle.ForwardDirection,game.Route,RouteAvailability.None);
            if(!approach.Any(e=>e.EndNodeUid==closest.Path.EntryNodeUid))
            {reason="Without a route, the junction has not been established as unavoidable";return null;}
            var alternatives=throughTraffic!.From(closest.Path.EntryNodeUid).SelectMany(p=>p.LanePaths).ToArray();
            if(alternatives.Length==0||alternatives.Select(p=>First(p,nearby.TrafficSignals)?.Id).Any(id=>id!=closest.Control.Id))
            {reason="Without a route, forward continuations do not share a single signal group";return null;}
        }
        var matches=game.TrafficSignals.Signals.Where(s=>closest.Control.Lamps.Any(l=>Vector3.Distance(l.Position,s.Position)<=1.5f
            &&Math.Abs(Quaternion.Dot(l.Rotation,s.Rotation))>=.985f)).ToArray();
        if(matches.Length==0){reason="No live signal group matches the position and heading";return null;}
        if(matches.Select(s=>s.Phase).Distinct().Count()!=1||matches.Max(s=>s.PhaseRemaining)-matches.Min(s=>s.PhaseRemaining)>.25f)
        {reason="Live phase or countdown differs within the group";return null;}
        reason="Bound the unavoidable signal group";
        return new(closest.Control,matches.MaxBy(s=>s.PhaseRemaining)!,game.TrafficSignals.ReceivedAt,closest.Distance!.Value);
    }
    private static IEnumerable<PrefabLanePath> ParallelApproaches(LaneNavigationPlan route,NearbyMapSnapshot nearby)
    {
        foreach(var section in route.Sections)
        {
            var planned=section.Path;
            if(First(planned,nearby.TrafficSignals) is not {} control)continue;
            var outgoing=nearby.NativeGraph?.From(planned.EntryNodeUid)??nearby.PrefabPaths;
            var edge=outgoing.FirstOrDefault(e=>e.Id==section.EdgeId&&e.StartNodeUid==planned.EntryNodeUid&&e.EndNodeUid==planned.ExitNodeUid);
            // A route can select a representative lane on a multilane passage. Another lane on that
            // passage can confirm the stop only when every legal lane shares the planned control.
            if(edge is null||edge.LanePaths.Count<2||edge.LanePaths.Any(l=>l.PrefabUid!=planned.PrefabUid
                ||First(l,nearby.TrafficSignals)?.SignalId!=control.SignalId))continue;
            foreach(var lane in edge.LanePaths)if(!ReferenceEquals(lane,planned))yield return lane;
        }
    }
    private void PrepareUnroutedApproach(NearbyMapSnapshot nearby)
    {
        if(ReferenceEquals(previousMap,nearby.Map)&&ReferenceEquals(previousPaths,nearby.PrefabPaths))return;
        Reset();
        previousMap=nearby.Map;previousPaths=nearby.PrefabPaths;
        paths=new(nearby.Map,nearby.PrefabPaths,native:nearby.NativeGraph,
            playerAccess:nearby.Data is {} data?data.SpeedLimits.RoadPlayerAccess:null);
        throughTraffic=(nearby.NativeGraph??new NativeLaneGraph(paths.GetNavigationGraph())).ThroughTraffic;
    }
    private static TrafficSignalControl? First(PrefabLanePath path,TrafficSignalMap controls)
        =>path.CurveIndices.Select(i=>controls.Find(path.PrefabUid,i))
            .FirstOrDefault(c=>c is not null && (c.Kind & TrafficSignalKind.TrafficLight) != 0);
    private static double? WaitingDistance(TrafficSignalControl control,Vector3 position,Vector3 heading)
    {
        var delta=control.StopPoint-position;float vertical=Math.Abs(delta.Y);delta.Y=0;
        float along=Vector3.Dot(delta,control.Forward);
        float lateral=(delta-control.Forward*along).Length();
        return along>=0&&along<=MaximumWaitingDistance&&lateral<=1.8f&&vertical<=3
            &&Vector3.Dot(heading,control.Forward)>=.85f?along:null;
    }
}

public sealed record TrafficLightDecision(TrafficLightDiagnostic Diagnostic,string? NoticeId=null);

/// <summary>One reminder per real red phase, using observed countdown progress rather than a guessed global cycle.</summary>
public sealed class TrafficLightReminderPolicy
{
    public const double StoppedSpeedTolerance=.001;
    private string? session,target;
    private SignalPhase? phase;
    private float? remaining;
    private DateTimeOffset previousAt,progressAt;
    private DateTimeOffset? stoppedAt;
    private bool clockVerified,notified;
    private long cycle;
    public TrafficLightDecision Update(GameDataSnapshot data,TrafficSignalSelection? selection,DateTimeOffset now,string missingReason,bool audioReady=true)
    {
        if(session!=data.SessionId){Reset();session=data.SessionId;}
        if(!data.IsVehicleUsable||data.Vehicle is not {SdkActive:true,Paused:false} vehicle)
        {ClearTiming();return new(new("Paused or position unavailable; reminder withdrawn"));}
        if(selection is null){ClearTiming();return new(new(missingReason));}
        var signal=selection.Signal;
        TrafficLightDiagnostic Diagnostic(string state,bool queued=false)=>new(state,selection.Control.Id,signal.Phase,
            signal.PhaseRemaining,selection.StopDistance,clockVerified,queued);
        if(now<selection.ReceivedAt||now-selection.ReceivedAt>TimeSpan.FromMilliseconds(500)
            ||now<vehicle.ReceivedAt||now-vehicle.ReceivedAt>TimeSpan.FromSeconds(1))
        {ClearTiming();return new(Diagnostic("Live signal phase or vehicle sample is stale"));}
        string key=selection.Control.Id;
        bool changed=target!=key;
        bool newRed=signal.Phase==SignalPhase.Red&&(changed||phase!=SignalPhase.Red
            ||remaining is {} old&&signal.PhaseRemaining>old+.5f);
        if(changed){target=key;ClearTiming();notified=false;}
        if(newRed){cycle++;notified=false;ClearTiming();}
        if(previousAt!=default&&selection.ReceivedAt>previousAt&&remaining is {} before&&phase==signal.Phase)
        {
            double seconds=(selection.ReceivedAt-previousAt).TotalSeconds;
            double consumed=before-signal.PhaseRemaining;
            if(seconds>=.05&&consumed>0)
            {
                clockVerified=consumed/seconds is >=.65 and <=1.35;
                if(clockVerified)progressAt=selection.ReceivedAt;
            }
        }
        if(previousAt==default||phase!=signal.Phase||(selection.ReceivedAt-previousAt).TotalSeconds>=.05)
        {previousAt=selection.ReceivedAt;remaining=signal.PhaseRemaining;phase=signal.Phase;}
        if(Math.Abs(vehicle.SpeedMetersPerSecond)>StoppedSpeedTolerance)
        {stoppedAt=null;return new(Diagnostic("Vehicle is still moving; reminder withheld"));}
        stoppedAt??=now;
        if(signal.Phase!=SignalPhase.Red)return new(Diagnostic("Signal is outside the red waiting phase"));
        if(!clockVerified||now-progressAt>TimeSpan.FromMilliseconds(500))return new(Diagnostic("Waiting to verify that the countdown advances in real seconds"));
        if(now-stoppedAt<TimeSpan.FromMilliseconds(400))return new(Diagnostic("Waiting to confirm the vehicle has stopped"));
        if(signal.PhaseRemaining<=0)return new(Diagnostic("Red phase expired; reminder withdrawn"));
        if(notified)return new(Diagnostic("This red phase has already been announced"));
        if(signal.PhaseRemaining>1)return new(Diagnostic("The red phase has not reached its final second"));
        if(!audioReady)return new(Diagnostic("The recorded reminder audio is not ready"));
        notified=true;
        return new(Diagnostic("Scheduled the upcoming green signal reminder",true),selection.Control.Id+":red:"+cycle);
    }
    internal void Reset()
    {
        session = target = null;
        phase = null;
        remaining = null;
        cycle = 0;
        notified = false;
        ClearTiming();
    }
    private void ClearTiming(){previousAt=default;progressAt=default;stoppedAt=null;clockVerified=false;}
}

public sealed class TrafficLightReminderRuntime
{
    public const string Text = Core.Spoken.GreenLight.Wording + "。";
    public const string Source="traffic-light";
    internal static readonly Core.SpeechUtterance Cue = Core.SpeechTemplates.GreenLight.Instance.Create();
    private readonly TrafficSignalBinder binder=new();
    private readonly TrafficLightReminderPolicy policy=new();
    private readonly GuidanceCoordinator guidance;
    private readonly bool enabled;
    public TrafficLightReminderRuntime(GuidanceCoordinator guidance,TrafficLightReminderOptions options)
    {
        this.guidance=guidance;enabled=options.Enabled;
        if(enabled)guidance.PrepareNotification(Source, Cue);
    }
    public TrafficLightDiagnostic Process(GameDataSnapshot data,NearbyMapSnapshot map,NavigationDiagnostic navigation,DateTimeOffset now)
    {
        if(!enabled){guidance.WithdrawNotifications(Source);return new("Experimental reminder disabled");}
        string reason="Waiting for vehicle and signal group data";
        var selected=data.IsVehicleUsable?binder.Match(data,map,navigation,out reason):null;
        var decision=policy.Update(data,selected,now,reason,guidance.IsPrepared(Cue));
        // A preparation notice expires when the binding, red phase or waiting condition no longer applies.
        if(decision.NoticeId is {} id)guidance.Notify(Source, data.SessionId, new(id, Cue.Text) { Content = Cue.Content });
        else if(decision.Diagnostic.State!="This red phase has already been announced")guidance.WithdrawNotifications(Source);
        return decision.Diagnostic;
    }
    public TrafficLightDiagnostic Suspend(GameDataSnapshot data,DateTimeOffset now,string reason)
    {
        guidance.WithdrawNotifications(Source);
        return policy.Update(data,null,now,reason).Diagnostic;
    }

    internal void Reset()
    {
        binder.Reset();
        policy.Reset();
    }
}
