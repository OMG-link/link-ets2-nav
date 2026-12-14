using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.Map;

internal readonly record struct CameraSpeedStations(int FirstVisit, double Start, int LastVisit, double Goal);

/// <summary>Simulates temporary limits only along the selected player-to-camera path.</summary>
public sealed class SpeedLimitResolver
{
    private const double StationPrecision = 0.000001;
    private readonly record struct RoutePoint(int Visit,double Along,Vector3 Position);
    private readonly RoadTrafficRuleData data;
    private readonly RoadPathSource paths;
    private readonly Func<RouteEdge,MapQueryIssue>? missingProjection;
    public SpeedLimitResolver(RoadTrafficRuleData data,RoadPathSource paths,Func<RouteEdge,MapQueryIssue>? missingProjection=null)
    {
        this.paths=paths;
        this.missingProjection=missingProjection;
        this.data=data.SignProjections is not null||data.Error is not null?data:
            ProjectedSignBuilder.Build(data,paths.GetNavigationGraph().Where(e=>e.Id.StartsWith("prefab:")).ToArray());
    }
    internal SpeedLimitResult ResolveCameraEvent(GameDataSnapshot game, RouteReferenceProjection player, CameraRouteEvent target)
    {
        var camera = new MonitoredCamera(target.Camera.Id, target.ActionPoint.Position, target.Camera.TravelDirection);
        if (data.Error is not null)
            return Unavailable(data.Error, MapQueryFailureKind.DefinitionUnavailable, camera.MonitoringPosition);
        var path = player.Structure.Route;
        return ResolveBetween(player.VehiclePosition, game.Vehicle?.CurrentSpeedLimitKph, camera, path,
            player.Along, target.Along, player.Visit, target.Visit, player.Structure.Starts);
    }

    internal static CameraSpeedStations? ReferenceStations(ProjectedSignIndex signs, RouteReferenceProjection player, CameraRouteEvent target)
    {
        for (int i = player.Visit; i <= target.Visit; i++)
            if (!signs.Contains(player.Structure.Route[i])) return null;
        return new(player.Visit, player.Along, target.Visit, target.Along);
    }

    private SpeedLimitResult ResolveBetween(Vector3 position, double? currentSdkKph, MonitoredCamera camera,
        IReadOnlyList<RouteEdge> route, double start, double goal,
        int firstVisit, int lastVisit, IReadOnlyList<double> sharedStarts)
    {
        var projections = data.SignProjections!;
        int? temporary=currentSdkKph is >0 and <=300?(int)Math.Round(currentSdkKph.Value):null;
        bool unknown=temporary is null;bool? urban=null,motorway=null;
        string reason=temporary.HasValue?"Initialized from the current SDK speed limit":"No initial speed limit is available";
        double offset=sharedStarts[firstVisit];RoutePoint target=default;RoutePoint? source=null;string? lastSign=null;
        for(int visit=firstVisit;visit<route.Count&&visit<=lastVisit;visit++)
        {
            var road=route[visit];
            double length=sharedStarts[visit+1]-offset;
            if(visit==firstVisit)source=new(visit,Math.Max(0,start-offset),position);
            if(!projections.Contains(road))return Unavailable("Sign projections for the route section have not loaded",
                MapQueryFailureKind.DefinitionUnavailable,camera.MonitoringPosition,missingProjection?.Invoke(road));
            bool fixedStation = projections.TryReference(road, out _);
            RouteEdge? sampledRoad = null;
            var signs = projections.OnReference(road);
            var events = signs.Select(sign => (Sign: sign,
                At: fixedStation || road.ObservedLane is not null ? sign.AlongMeters :
                    SpeedLimitGeometry.Nearest(sign.Position,
                        sampledRoad ??= road with { Points = SampledGeometry.Expand(road.Points) })?.Along))
                .Where(item => item.At.HasValue).OrderBy(item => item.At).ThenBy(item => item.Sign.SignId, StringComparer.Ordinal);
            foreach(var item in events)
            {
                double at=offset+item.At!.Value;
                bool outside = fixedStation
                    ? at + StationPrecision < start || at + StationPrecision >= goal
                    : at <= start + .01 || at > goal + .01;
                if(outside||lastSign==item.Sign.SignId)continue;
                lastSign=item.Sign.SignId;var action=item.Sign.Action;
                if(action.Unsupported){unknown=true;reason="Route sign is unverified: "+lastSign;continue;}
                // There is one active temporary value, not a stack. One reset clears it all.
                if(action.Reset){temporary=null;unknown=false;}
                if((action.Urban.HasValue&&action.Urban!=urban)||(action.Motorway.HasValue&&action.Motorway!=motorway))source=null;
                if(action.Urban.HasValue)urban=action.Urban;
                if(action.Motorway.HasValue)motorway=action.Motorway;
                if(action.SetKph.HasValue){temporary=action.SetKph;unknown=false;source=new(visit,item.At.Value,item.Sign.Position);}
                reason=(action.Reset&&!action.SetKph.HasValue?"Limit cancellation sign ":"Route sign ")+lastSign;
            }
            target=new(visit,Math.Clamp(goal-offset,0,length),camera.MonitoringPosition);offset+=length;
        }
        if(unknown)return Unavailable(reason,MapQueryFailureKind.DefinitionUnavailable,camera.MonitoringPosition);
        return Compose(route,source,target,temporary,urban,motorway,reason);
    }
    private SpeedLimitResult Unavailable(string reason,MapQueryFailureKind kind,Vector3 queryAnchor,MapQueryIssue? issue=null)
    {
        var problem=(issue??new MapQueryFailure(kind,reason)) with{QueryAnchor=queryAnchor};
        paths.ReportMapIssue(problem);
        return new(null,reason){MapIssue=problem};
    }
    private SpeedLimitResult Compose(IReadOnlyList<RouteEdge> route,RoutePoint? source,RoutePoint target,
        int? temporary,bool? urbanOverride,bool? motorway,string reason)
    {
        var position=target.Position;var road=route[target.Visit];
        var metadata=data.SignProjections!.Context(road);
        var regions=data.RegionIndex!.At(position);
        if(metadata is null)return Unavailable("Road country metadata is unavailable",MapQueryFailureKind.DefinitionUnavailable,position);
        var resolved=metadata.QueryCountry();
        if(resolved.Issue is {} issue&&issue is not UndeterminedRoadCountry)return Unavailable(issue.Reason,MapQueryFailureKind.DefinitionUnavailable,position,issue);
        string? country=resolved.Value;
        if(regions.Any(r=>r.Unsupported))return Unavailable("The traffic area has unsupported speed limit rules",MapQueryFailureKind.DefinitionUnavailable,position);
        string? speedClass=metadata?.ClassFor(road);
        if(motorway==true)speedClass="motorway";
        if(speedClass is null)return Unavailable("The monitored road has an unsupported lane class or variant",MapQueryFailureKind.DefinitionUnavailable,position);
        if(!TruckSpeedLimitRules.TryGet(data.Limits,country,speedClass,out var rule,out bool usedDefault))
            return Unavailable("Missing truck speed limit rule: "+country+"/"+speedClass,MapQueryFailureKind.DefinitionUnavailable,position);
        if(usedDefault)reason+="; "+TruckSpeedLimitRules.DefaultReasonFor(country,speedClass);
        bool urban=urbanOverride??regions.Any(r=>r.Urban);
        int baseline=urban?rule.Urban:rule.Rural;
        int? value=temporary??baseline;
        if(value is not >0)return Unavailable("The default road limit or limit after cancellation is unknown",MapQueryFailureKind.DefinitionUnavailable,position);
        if(rule.Maximum>0&&value>=rule.Maximum){value=rule.Maximum;reason+="; maximum truck speed";}
        int? area=regions.Where(r=>r.SetKph is >0).Min(r=>r.SetKph);
        if(area.HasValue){value=Math.Min(value.Value,area.Value);reason+="; traffic area limit";}
        bool useDefault=temporary is null;
        if(baseline>0&&value>baseline)
        {
            if(source is {} from&&country is not null&&SameEnvironment(route,from,target,country,speedClass,urban,urbanOverride,motorway))
                reason+="; speed limit conditions are consistent along the route";
            else {value=baseline;useDefault=true;}
        }
        if(useDefault&&baseline>0)reason+="; "+(urban?"default urban limit":"default national road limit");
        return new(value,"Experimental estimate: "+reason+"; "+country+"/"+speedClass);
    }

    private bool SameEnvironment(IReadOnlyList<RouteEdge> route,RoutePoint source,RoutePoint target,
        string country,string speedClass,bool urban,bool? urbanOverride,bool? motorway)
    {
        var regions=data.RegionIndex!;
        if(urbanOverride is null&&regions.At(source.Position).Any(r=>r.Urban)!=urban)return false;
        for(int visit=source.Visit;visit<=target.Visit;visit++)
        {
            var road=route[visit];var metadata=data.SignProjections!.Context(road);
            if(metadata?.QueryCountry().Value!=country||(motorway!=true&&metadata.ClassFor(road)!=speedClass))return false;
            if(urbanOverride.HasValue)continue;
            double from=visit==source.Visit?source.Along:0;
            double to=visit==target.Visit?target.Along:double.PositiveInfinity;
            double along=0;
            var points = SampledGeometry.Expand(road.Points);
            int seam = 0;
            for(int i=1;i<points.Count&&along<to;i++)
            {
                if(RouteGeometry.AtSeam(road.SegmentStarts, i, ref seam))continue;
                var a=points[i-1];var b=points[i];double length=RouteGeometry.SegmentLength(a,b);
                if(length>0&&along+length>from)
                {
                    var first=Vector3.Lerp(a,b,(float)Math.Max(0,(from-along)/length));
                    var last=Vector3.Lerp(a,b,(float)Math.Min(1,(to-along)/length));
                    if(!regions.MatchesUrbanAlong(first,last,urban))return false;
                }
                along+=length;
            }
        }
        return true;
    }
}
