using System.Runtime.CompilerServices;
using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using LinkEts2Nav.Core;
using TruckLib;
using TruckLib.ScsMap;
using TruckLib.Sii;
namespace LinkEts2Nav.Map;

public sealed class TrafficRuleDefinitionReader
{
    private readonly Dictionary<string,LimitAction> signs=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> signRules=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> cityCountries=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Unit> roadLooks=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Unit> roadUnits=new(StringComparer.Ordinal);
    private readonly HashSet<string> singleTrackLanes=new(StringComparer.Ordinal);
    private readonly HashSet<string> playerForbiddenLanes=new(StringComparer.Ordinal);
    private readonly Dictionary<string,bool?> lanePlayerAccess=new(StringComparer.Ordinal);
    private readonly PlayerAccessRules playerAccess;
    private readonly Dictionary<string,string> laneClasses=new(StringComparer.Ordinal);
    private readonly HashSet<string> speedClasses=new(StringComparer.Ordinal);
    private readonly Dictionary<string,TruckSpeedLimit> limits=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Unit> rules=new(StringComparer.Ordinal);
    private readonly Dictionary<byte,string> countryNames=new();
    internal IReadOnlyDictionary<byte, string> CountryNames => countryNames;
    private readonly CitySignNameReader citySignNames;
    private TruckLib.ScsMap.Map? indexedHost;
    private RoadCountryIndex? hostCountries;

    public TrafficRuleDefinitionReader(IFileSystem original,IReadOnlyList<string>? mods=null)
        :this(GameDataManager.From(original,mods)) { }
    public TrafficRuleDefinitionReader(GameDataManager fs)
    {
        playerAccess=new(rules);
        citySignNames=new(fs);
        IEnumerable<Unit> Files(string directory,string prefix) => fs.GetFiles(directory)
            .Where(p=>fs.GetParent(p).TrimEnd('/')==directory.TrimEnd('/')
                && Path.GetFileName(p).StartsWith(prefix,StringComparison.Ordinal)&&p.EndsWith(".sii",StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).SelectMany(p=>fs.GetSii(p).Units);
        foreach(var u in Files("/def/world/","traffic_rules"))rules[u.Name]=u;
        foreach(var u in Files("/def/world/","traffic_lane").Where(u=>u.Class=="traffic_lane_data"))
        {
            string speedClass = Text(u,"speed_class");
            laneClasses[u.Name]=speedClass;
            if (speedClass.Length > 0) speedClasses.Add(speedClass);
            if(Values(u,"traffic_rules").Select(Link).Any(name=>HasSingleTrackRule(name,[])))singleTrackLanes.Add(u.Name);
            lanePlayerAccess[u.Name]=playerAccess.Read(Values(u,"traffic_rules").Select(Link));
            if(lanePlayerAccess[u.Name]==false)playerForbiddenLanes.Add(u.Name);
        }
        foreach(var u in Files("/def/world/","road_look"))roadUnits[u.Name]=u;
        foreach(var u in roadUnits.Values.Where(u=>u.Class=="road_look"))
            roadLooks[u.Name.Split('.').Last()]=u;
        foreach(var u in Files("/def/world/","sign").Where(u=>u.Class=="sign_model"))
        {
            string model=u.Name.Split('.').Last();
            signRules[model]=Link(Value(u,"traffic_rule"));signs[model]=Action(signRules[model],[]);
        }
        foreach(var u in Files("/def/","city").Where(u=>u.Class=="city_data"))
            cityCountries[u.Name.Split('.').Last()]=Link(Value(u,"country")).Split('.').Last();
        var countryUnits=Files("/def/","country").Where(u=>u.Class=="country_data").ToArray();
        foreach(var group in countryUnits.Select(u=>(Name:u.Name.Split('.').Last(),Ids:Numbers(u,"country_id")))
            .Where(p=>p.Ids.Length==1&&p.Ids[0] is >0 and <=255).GroupBy(p=>(byte)p.Ids[0]))
        {
            var names=group.Select(p=>p.Name).Distinct(StringComparer.Ordinal).ToArray();
            if(names.Length==1)countryNames[group.Key]=names[0];
        }
        var countries=countryUnits.Select(u=>u.Name.Split('.').Last())
            .Concat(cityCountries.Values).Where(p=>!string.IsNullOrEmpty(p)).Distinct().ToArray();
        foreach(string country in countries)
        {
            string directory="/def/country/"+country;
            if(!fs.DirectoryExists(directory))continue;
            foreach(var u in fs.GetFiles(directory).Where(p=>Path.GetFileName(p).StartsWith("speed_limits",StringComparison.Ordinal)&&p.EndsWith(".sii",StringComparison.Ordinal))
                .OrderBy(p=>Path.GetFileName(p)=="speed_limits.sii"?0:1).ThenBy(p=>p,StringComparer.Ordinal)
                .SelectMany(p=>fs.GetSii(p).Units).Where(u=>Text(u,"vehicle_speed_class")=="truck"))
            {
                var classes=Values(u,"lane_speed_class").Select(Link).ToArray();
                var rural=Numbers(u,"limit");var urban=Numbers(u,"urban_limit");var maximum=Numbers(u,"max_limit");
                for(int i=0;i<classes.Length;i++)if(i<rural.Length&&i<urban.Length)
                    limits[country+"/"+classes[i]]=new(rural[i],urban[i],i<maximum.Length?maximum[i]:0);
            }
        }
    }

    public void PrepareHost(TruckLib.ScsMap.Map? hostMap, CancellationToken cancellationToken = default)
    {
        if (hostMap is not null && !ReferenceEquals(indexedHost, hostMap))
        {
            hostCountries = RoadCountryIndex.Build(hostMap, countryNames, cancellationToken);
            indexedHost = hostMap;
        }
    }

    /// <summary>Prepared host country plus directed road category, excluding signs and traffic/city areas.</summary>
    public SpeedLimitResult RoadCategoryLimit(Road road,bool forward)
    {
        if(hostCountries is null)return new(null,"The host country index is not ready");
        return RoadCategoryLimit(road,forward,hostCountries);
    }

    internal Func<Road,bool,SpeedLimitResult> RouteSpeedLookup(TruckLib.ScsMap.Map route,CancellationToken token)
    {
        var countries=RoadCountryIndex.Build(route,countryNames,token);
        return (road,forward)=>RoadCategoryLimit(road,forward,countries);
    }

    private SpeedLimitResult RoadCategoryLimit(Road road,bool forward,RoadCountryIndex countries)
    {
        var result = countries.QueryCountry(road.Uid);
        return CategoryLimit(result, RoadClass(road, forward ? road.LeftHandTraffic : !road.LeftHandTraffic));
    }

    internal bool KnowsRoadLook(Road road) => roadLooks.ContainsKey(road.RoadType.ToString());

    internal SpeedLimitResult RoadCategoryLimit(RoadNavigationData road, bool forward)
        => CategoryLimit(road.QueryCountry(), road.Direction(forward).SpeedClass);

    private SpeedLimitResult CategoryLimit(MapQueryResult<string> result, string? speedClass)
    {
        if(result.Issue is {} issue&&issue is not UndeterminedRoadCountry)return new(null,issue.Reason){MapIssue=issue};
        string? country=result.Value;
        if(speedClass is null)return new(null,"The road class or variant is unknown");
        if(!TruckSpeedLimitRules.TryGet(limits,country,speedClass,out var rule,out bool usedDefault)||rule.Rural<=0)
            return new(null,"Missing truck speed limit for country and road class: "+country+"/"+speedClass);
        return new(rule.Maximum>0?Math.Min(rule.Rural,rule.Maximum):rule.Rural,(country??"undetermined country")+"/"+speedClass
            +(usedDefault?"; "+TruckSpeedLimitRules.DefaultReasonFor(country,speedClass):""));
    }

    public RoadTrafficRuleData Build(TruckLib.ScsMap.Map map) => Build(map,CancellationToken.None);

    public RoadTrafficRuleData Build(TruckLib.ScsMap.Map map,CancellationToken cancellationToken, TruckLib.ScsMap.Map? hostMap = null, IReadOnlyList<LimitRegion>? regionsOverride = null)
        => Build(map, LoadedMapItems.Enumerate(map.MapItems.Values).OfType<Sign>()
            .Where(sign => sign.Node is Node).Select(ReadSign).OfType<LimitSign>(),
            cancellationToken, hostMap, regionsOverride);

    internal RoadTrafficRuleData Build(TruckLib.ScsMap.Map map, IEnumerable<LimitSign> placedSigns,
        CancellationToken cancellationToken, TruckLib.ScsMap.Map? hostMap, IReadOnlyList<LimitRegion>? regionsOverride,
        GameDataManager? dataset = null)
    {
        var roads=new Dictionary<ulong,RoadSpeedContext>();
        foreach(var road in map.MapItems.Values.OfType<Road>().Where(r=>r.Node is Node&&r.ForwardNode is Node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (dataset?.RoadNavigationForWindow(road) is {} navigation)
            {
                roads.Add(road.Uid, navigation.SpeedContext);
                continue;
            }
            var points=SampleRoadReference(road);
            var left=RoadClass(road,true);var right=RoadClass(road,false);
            string? cls=left==right?left:left??right;
            roads[road.Uid]=new(new(road.Uid.ToString("X16"),road.Node.Uid,road.ForwardNode.Uid,points),cls)
            { SingleTrack=IsSingleTrack(road,true)&&IsSingleTrack(road,false),
              DirectionalClasses=road.LeftHandTraffic?new(left,right):new(right,left),
              ForwardTraffic=HasLanes(road,road.LeftHandTraffic),ReverseTraffic=HasLanes(road,!road.LeftHandTraffic) };
        }
        var regions=regionsOverride??ReadRegions(map);
        if (dataset is null) PrepareHost(hostMap, cancellationToken);
        var uncached = roads.Where(pair => pair.Value.Navigation is null).Select(pair => pair.Key).ToArray();
        if (uncached.Length > 0)
        {
            var countryIndex=RoadCountryIndex.Build(map,countryNames,cancellationToken);
            foreach(ulong uid in uncached)
                roads[uid]=roads[uid] with{CountryQuery=()=>countryIndex.QueryCountry(uid)};
        }
        return new(roads,placedSigns.ToArray(),regions,limits,null);
    }
    internal static Vector3[] SampleRoadReference(Road road) => RoadReference(road).ToArray();

    private static SampledGeometry RoadReference(Road road)
    {
        int count = Math.Clamp((int)Math.Ceiling(road.Length / 5), 16, 256);
        return new UniformCurveGeometry(count, i => road.InterpolateCurve((float)i / count).Position);
    }

    internal void PrepareSignText(Sign sign)
    {
        if (!signs.TryGetValue(sign.Model.ToString(), out var action) || !action.Urban.HasValue) return;
        if (!action.Unsupported && action.SetKph.HasValue) _ = citySignNames.TrafficRule(sign);
        if (action.Urban == true) _ = citySignNames.Read(sign);
    }

    internal LimitSign? ReadSign(Sign sign) => ReadSign(sign, sign.Node);

    internal LimitSign? ReadSign(Sign sign, INode node)
    {
        string model = sign.Model.ToString();
        if (!signs.TryGetValue(model, out var action) || !action.Relevant) return null;

        bool hasTemplate = !string.IsNullOrEmpty(sign.SignTemplate) || sign.SignOverrides?.Count > 0;
        // A fixed urban transition belongs to the model rule. Its editable template
        // supplies the city name/layout. Numeric or unresolved rules need the template check.
        bool fixedUrban = action.Urban.HasValue && !action.Unsupported && (action.SetKph is null ||
            citySignNames.TrafficRule(sign) == signRules.GetValueOrDefault(model));
        return new(new SignIdentity(sign.Uid).ToString(), node.Position,
            Vector3.Transform(-Vector3.UnitZ, node.Rotation), sign.FollowRoadDir, action, hasTemplate && !fixedUrban)
        {
            CityName = action.Urban == true ? citySignNames.Read(sign) : null
        };
    }

    internal LimitSign? ReadSign(PrefabSignLocator locator)
        => signs.TryGetValue(locator.Model, out var action) && action.Relevant
            ? new(locator.Id.ToString(), locator.Position, locator.Direction, false, action) : null;

    public IReadOnlyList<LimitRegion> ReadRegions(TruckLib.ScsMap.Map map)
    {
        var regions=new List<LimitRegion>();

        foreach(var city in map.MapItems.Values.OfType<CityArea>().Where(c=>c.Node is Node))
        {
            var p=city.Node.Position;float x=city.Width/2,z=city.Height/2;
            var country=cityCountries.GetValueOrDefault(city.Name.ToString());
            if(string.IsNullOrWhiteSpace(country))country=null;

            var corners=new[]{new Vector3(-x,0,-z),new Vector3(x,0,-z),new Vector3(x,0,z),new Vector3(-x,0,z)}
                .Select(v=>p+Vector3.Transform(v,city.Node.Rotation)).ToArray();
            // City items declare city membership, not the urban traffic rule.
            regions.Add(new(city.Uid.ToString("X16"),corners,0,false)
                {Country=country,OwnerSector=TruckLib.ScsMap.Map.GetSectorOfCoordinate(p)});
        }
        foreach(var area in map.MapItems.Values.OfType<TrafficArea>().Where(a=>a.Nodes.All(n=>n is Node)))
        {
            var action=Action("traffic_rule."+area.Rule,[]);
            if(action.Urban==true||action.SetKph.HasValue||action.Unsupported)
                regions.Add(new(area.Uid.ToString("X16"),area.Nodes.Select(n=>n.Position).ToArray(),area.Range,
                    action.Urban==true,action.SetKph)
                { OwnerSector=TruckLib.ScsMap.Map.GetSectorOfCoordinate(area.Nodes.Select(n=>n.Position).Aggregate(Vector3.Zero,(a,b)=>a+b)/area.Nodes.Count),
                  Unsupported=action.Unsupported });
        }
        return regions;
    }

    // TrafficRule selects lane_variant; Variant selects model_variants within that lane variant.
    // Resolve only variants explicitly owned by this road look, never by their name suffix.
    // An unresolved template is not proof that traffic is forbidden. An explicitly empty lane list is.
    // Use the host's 4.5m lane-width convention to bound a native road interface.
    // Missing/variant-empty lane declarations do not produce an invented portal.
    public double? ReferenceHalfWidth(Road road)
    {
        var left=RoadLanes(road,true);var right=RoadLanes(road,false);
        if(left is not {Length:>0}||right is not {Length:>0})return null;
        int lanes=left.Max(l=>l.Length)+right.Max(l=>l.Length);
        return lanes>0?lanes*4.5/2:null;
    }

    private bool HasLanes(Road road,bool left)=>RoadLanes(road,left)?.Any(l=>l.Length>0)??true;

    /// <summary>Strict evidence for directed traffic; unresolved definitions stay unknown.</summary>
    public (bool? Forward,bool? Reverse) RoadTrafficDirections(Road road)
    {
        bool? Known(bool left)
        {
            var lanes=RoadLanes(road,left);
            if(lanes is null)return null;
            if(lanes.Any(a=>a.Any(v=>!laneClasses.ContainsKey(Link(v)))))return null;
            var states=lanes.Select(a=>a.Length>0).Distinct().ToArray();
            return states.Length==1?states[0]:null;
        }
        return (Known(road.LeftHandTraffic),Known(!road.LeftHandTraffic));
    }

    /// <summary>Native permissions of the requested road direction. Missing evidence is not a prohibition.</summary>
    public bool? RoadPlayerAccess(Road road,bool forward)
    {
        var configurations=RoadLanes(road,forward?road.LeftHandTraffic:!road.LeftHandTraffic);
        if(configurations is null||configurations.Length==0)return null;
        bool? Configuration(object[] lanes)
        {
            if(lanes.Length==0)return false;
            var values=lanes.Select(l=>lanePlayerAccess.GetValueOrDefault(Link(l))).ToArray();
            if(values.Any(v=>v==true))return true;
            return values.All(v=>v==false)?false:null;
        }
        var states=configurations.Select(Configuration).Distinct().ToArray();
        return states.Length==1?states[0]:null;
    }
    /// <summary>Native direction lanes, ordered left to right as seen by the driver.
    /// SCS road_look arrays run from road centre to border; differing variants remain unknown.</summary>
    public IReadOnlyList<bool?>? RoadLanePlayerAccess(Road road,bool forward)
    {
        var configurations=RoadLanes(road,forward?road.LeftHandTraffic:!road.LeftHandTraffic);
        if(configurations is not {Length:>0}||configurations.Select(c=>c.Length).Distinct().Count()!=1)return null;
        var lanes=Enumerable.Range(0,configurations[0].Length).Select(i=>
        {
            var permissions=configurations.Select(c=>lanePlayerAccess.GetValueOrDefault(Link(c[i]))).Distinct().ToArray();
            return permissions.Length==1?permissions[0]:null;
        }).ToArray();
        if(road.LeftHandTraffic)Array.Reverse(lanes);
        return Array.AsReadOnly(lanes);
    }
    public bool? RulePlayerAccess(string name)=>name is "cross_line" or "cross_line_s" ? null : playerAccess.Read(string.IsNullOrEmpty(name)||name.StartsWith("traffic_rule.",StringComparison.Ordinal)?name:"traffic_rule."+name);

    private bool HasSingleTrackRule(string name,HashSet<string> seen)
    {
        if(!seen.Add(name)||!rules.TryGetValue(name,out var rule))return false;
        return Text(rule,"rule")=="single_track"||Values(rule,"additional_rules").Select(Link)
            .Any(child=>HasSingleTrackRule(child,seen));
    }
    private bool IsSingleTrack(Road road,bool left)
    {
        var configurations=RoadLanes(road,left);
        return configurations is {Length:>0}&&configurations.All(lanes=>lanes.Length>0&&lanes.All(l=>singleTrackLanes.Contains(Link(l))));
    }

    private string? RoadClass(Road road,bool left)
    {
        var lanes=RoadLanes(road,left);
        if(lanes is null)return null;
        var classes=lanes.Select(LaneClass).ToArray();
        return classes.All(c=>c is not null)&&classes.Distinct(StringComparer.Ordinal).Count()==1?classes[0]:null;
    }

    private object[][]? RoadLanes(Road road,bool left)
    {
        if(!roadLooks.TryGetValue(road.RoadType.ToString(),out var look))return null;
        var side=left?road.Left:road.Right;
        string key=left?"lanes_left":"lanes_right";
        string selected=side.TrafficRule.ToString();
        string defaultVariant=Text(look,"lane_variant_default");
        if(string.IsNullOrEmpty(selected))selected=defaultVariant;
        var references=Values(look,"lane_variants").Select(Link).ToArray();
        if(references.Any(id=>!roadUnits.ContainsKey(id)))return null;
        // Model overrides may change lane rules, but are not intrinsically unknown.
        // Publish every applicable configuration; callers require agreement on
        // the requested property (speed class or presence of drivable lanes).
        var configurations=new List<object[]>();
        var models=side.VariantOverrides.Where(o=>o.Length>0).Select(o=>o.Variant.ToString())
            .Prepend(side.Variant.ToString()).Distinct(StringComparer.Ordinal);
        foreach(string model in models)
        {
            var variants=references.Select(id=>roadUnits[id])
                .Where(u=>Text(u,"lane_variant")==selected)
                .Select(u=>(Unit:u,Models:Values(u,"model_variants").Select(Link).ToArray()))
                .Where(p=>p.Models.Length==0||p.Models.Contains(model,StringComparer.Ordinal)).ToArray();
            if(variants.Any(p=>p.Models.Length>0))variants=variants.Where(p=>p.Models.Length>0).ToArray();
            if(variants.Length==0)
            {
                if(selected!=defaultVariant)return null;
                configurations.Add(Values(look,key).ToArray());
            }
            else configurations.AddRange(variants.Select(p=>Values(p.Unit.Attributes.ContainsKey(key)?p.Unit:look,key).ToArray()));
        }
        return configurations.ToArray();
    }

    private const double BaseLaneWidth = 4.5;
    internal const double LaneWidthAgreementMeters = 0.01;
    private readonly record struct RoadSideLayout(string? SpeedClass, double[] Centers, RoadLaneSource Source, bool OffsetFallback);

    internal RoadNavigationData ReadNavigation(Road road)
    {
        if (!roadLooks.TryGetValue(road.RoadType.ToString(), out var look))
            throw InvalidRoad(road, $"missing road look {road.RoadType}");

        var left = ResolveRoadSide(road, look, left: true);
        var right = ResolveRoadSide(road, look, left: false);
        var l = Layout(left, left.Lanes.Length, right.Lanes.Length, leftSide: true);
        var r = Layout(right, left.Lanes.Length, right.Lanes.Length, leftSide: false);
        double? lw = SideWidth(l.Centers), rw = SideWidth(r.Centers);
        if (lw.HasValue && rw.HasValue && Math.Abs(lw.Value - rw.Value) > LaneWidthAgreementMeters)
            throw InvalidRoad(road, $"directional lane widths differ ({lw:G9} m and {rw:G9} m)");
        double width = lw.HasValue && rw.HasValue ? (lw.Value + rw.Value) / 2 :
            lw ?? rw ?? (l.Centers.Length == 1 && r.Centers.Length == 1 ? Math.Abs(l.Centers[0] - r.Centers[0]) : BaseLaneWidth);
        if (!double.IsFinite(width) || width <= 0)
            throw InvalidRoad(road, $"invalid estimated lane width {width:G9}");

        var points = RoadReference(road);
        var reverse = new ReversedGeometry(points);
        var forwardLayout = road.LeftHandTraffic ? l : r;
        var backwardLayout = road.LeftHandTraffic ? r : l;
        bool singleTrack = SingleTrack(left.Lanes) && SingleTrack(right.Lanes);
        return new(road, points, width,
            Direction(forwardLayout, road.LeftHandTraffic ? left : right, points),
            Direction(backwardLayout, road.LeftHandTraffic ? right : left, reverse),
            RoadCountryIndex.CaptureCountry(road, countryNames), singleTrack);

        bool SingleTrack(object[] lanes) => lanes.Length > 0 && lanes.All(lane => singleTrackLanes.Contains(Link(lane)));

        DirectedRoad Direction(RoadSideLayout layout, ResolvedRoadSide side, SampledGeometry view)
        {
            RoadLaneRange? range = layout.Centers.Length > 0
                ? new(layout.Centers.Min() - width / 2, layout.Centers.Max() + width / 2)
                : l.Centers.Length + r.Centers.Length == 0 ? new(0, 0) : null;
            var permissions = side.Lanes.Select(lane => lanePlayerAccess.GetValueOrDefault(Link(lane))).ToArray();
            return new(layout.SpeedClass, view, layout.Centers, permissions, range, layout.Source, layout.OffsetFallback);
        }

        RoadSideLayout Layout(ResolvedRoadSide side, int leftCount, int rightCount, bool leftSide)
        {
            string offsetKey = leftSide ? "lane_offsets_left" : "lane_offsets_right";
            var offsets = Values(DefinitionFor(side.Variant, offsetKey), offsetKey).ToArray();
            int count = side.Lanes.Length;
            bool fallback = offsets.Length != 0 && offsets.Length != count;
            if (count == 0) return new(side.SpeedClass, [], side.Source, fallback);

            var offsetDefinition = DefinitionFor(side.Variant, "road_offset");
            double roadOffset = Value(offsetDefinition, "road_offset") is {} rawOffset ? Number(rawOffset, "road_offset") : 0;
            int sign = leftSide ? -1 : 1;
            double firstLane = leftCount > 0 && rightCount > 0 ? 0.5 : 0.5 - Math.Ceiling(count / 2.0);
            var centers = new double[count];
            for (int i = 0; i < count; i++)
            {
                double offset = 0;
                if (!fallback && offsets.Length != 0)
                    offset = offsets[i] switch
                    {
                        Vector2 vector => Number(vector.X, offsetKey),
                        ITuple { Length: 2 } tuple when tuple[0] is {} lateral => Number(lateral, offsetKey),
                        _ => throw InvalidRoad(road, $"invalid {offsetKey} tuple")
                    };
                double baseCenter = sign * BaseLaneWidth * (i + firstLane);
                centers[i] = baseCenter + sign * (roadOffset + offset);
            }
            if (centers.Any(center => !double.IsFinite(center)))
                throw InvalidRoad(road, $"nonfinite lane center from {offsetKey}");
            return new(side.SpeedClass, centers, side.Source, fallback);
        }

        Unit DefinitionFor(Unit? variant, string key) => variant?.Attributes.ContainsKey(key) == true ? variant : look;

        double Number(object raw, string key)
            => double.TryParse(Link(raw), NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
                && double.IsFinite(result) ? result : throw InvalidRoad(road, $"invalid {key} number");
    }

    private static double? SideWidth(double[] centers)
        => centers.Length < 2 ? null : (centers.Max() - centers.Min()) / (centers.Length - 1);

    private readonly record struct ResolvedRoadSide(object[] Lanes, Unit? Variant, string? SpeedClass, RoadLaneSource Source);

    private ResolvedRoadSide ResolveRoadSide(Road road, Unit look, bool left)
    {
        var side = left ? road.Left : road.Right;
        string key = left ? "lanes_left" : "lanes_right";
        string rule = side.TrafficRule.ToString();
        string defaultVariant = Text(look, "lane_variant_default");
        string selected = rule.Length > 0 ? rule : defaultVariant;
        var variants = Values(look, "lane_variants").Select(Link).Select(id =>
            roadUnits.GetValueOrDefault(id) ?? throw InvalidRoad(road, $"missing road template variant {id}"))
            .Where(variant => Text(variant, "lane_variant") == selected).ToArray();
        var baseLanes = Values(look, key).ToArray();
        if (variants.Length == 0)
        {
            if (rule.Length > 0 && speedClasses.Contains(rule))
                return new(baseLanes, null, rule, RoadLaneSource.SpeedClassCompatibility);
            var source = rule.Length == 0 ? RoadLaneSource.Base : RoadLaneSource.UndeclaredVariant;
            return new(baseLanes, null, LaneClass(baseLanes), source);
        }

        string model = side.Variant.ToString();
        var applicable = variants.Select(unit => (Unit: unit, Models: Values(unit, "model_variants").Select(Link).ToArray()))
            .Where(item => item.Models.Length == 0 || item.Models.Contains(model, StringComparer.Ordinal)).ToArray();
        if (applicable.Any(item => item.Models.Length != 0))
            applicable = applicable.Where(item => item.Models.Length != 0).ToArray();
        if (applicable.Length == 0)
            return selected == defaultVariant
                ? new(baseLanes, null, LaneClass(baseLanes), RoadLaneSource.Base)
                : new(baseLanes, null, null, RoadLaneSource.ModelMismatch);

        var first = applicable[0].Unit;
        var lanes = SelectedLanes(first);
        if (applicable.Skip(1).Any(item => !SelectedLanes(item.Unit).Select(Link).SequenceEqual(lanes.Select(Link))
            || !SameOffsets(item.Unit, first)))
            throw InvalidRoad(road, $"ambiguous road template variant {selected} for model {model}");
        return new(lanes, first, LaneClass(lanes), RoadLaneSource.TemplateVariant);

        object[] SelectedLanes(Unit unit) => unit.Attributes.ContainsKey(key) ? Values(unit, key).ToArray() : baseLanes;

        bool SameOffsets(Unit a, Unit b) => new[] { "road_offset", left ? "lane_offsets_left" : "lane_offsets_right" }
            .All(field => Values(a.Attributes.ContainsKey(field) ? a : look, field)
                .SequenceEqual(Values(b.Attributes.ContainsKey(field) ? b : look, field)));
    }

    private static NavigationContractException InvalidRoad(Road road, string detail)
        => new($"Road {road.Uid:X16} ({road.RoadType}): {detail}.");

    private string? LaneClass(IEnumerable<object> values)
    {
        var names=values.Select(Link).Where(name=>!playerForbiddenLanes.Contains(name)).ToArray();
        if(names.Length==0)return null;
        var classes=names.Select(n=>laneClasses.GetValueOrDefault(n)).ToArray();
        return classes.All(c=>!string.IsNullOrEmpty(c))&&classes.Distinct(StringComparer.Ordinal).Count()==1?classes[0]:null;
    }

    private LimitAction Action(string name,HashSet<string> seen)
    {
        if(string.IsNullOrEmpty(name))return new();
        if(!seen.Add(name))return new(Unsupported:true);
        if(name is "traffic_rule.urban_area" or "traffic_rule.urban_start")return new(Urban:true);
        if(name=="traffic_rule.urban_end")return new(Reset:true,Urban:false);
        if(name=="traffic_rule.crossroad_end")return new();
        if(!rules.TryGetValue(name,out var u))return new(Unsupported:name.Contains("limit",StringComparison.Ordinal)||name.Contains("urban",StringComparison.Ordinal));
        int? speed=null;bool reset=false,unsupported=false;bool? urban=null;bool? motorway=null;
        if(Text(u,"rule")=="lane")
        {
            var parameters=Values(u,"str_params").Select(Link).ToArray();
            if(parameters.Length>=2 && parameters[0]=="motorway")motorway=parameters[1]=="start"?true:parameters[1]=="end"?false:null;
        }
        if(Text(u,"rule")=="speed_limit")
        {
            var vehicles=Values(u,"str_params").Select(Link).ToArray();
            if(vehicles.Length>0&&!vehicles.Any(v=>v is "truck" or "truck_all" or "implicit"))return new();
            var numbers=Numbers(u,"num_params");
            if(numbers.Length==0)unsupported=true;
            else if(numbers[0]==0)reset=true;
            else if(numbers[0] is >0 and <=300)speed=numbers[0];
            else unsupported=true;
        }
        foreach(var child in Values(u,"additional_rules").Select(Link))
        {
            var a=Action(child,new HashSet<string>(seen));
            speed=a.SetKph??speed;reset|=a.Reset;urban=a.Urban??urban;motorway=a.Motorway??motorway;unsupported|=a.Unsupported;
        }
        return new(speed,reset,urban,unsupported,motorway);
    }
    private static object? Value(Unit u,string key)=>u.Attributes.TryGetValue(key,out var value)?(object)value:null;
    private static string Text(Unit u,string key)=>Link(Value(u,key));
    private static IEnumerable<object> Values(Unit u,string key)
    {var value=Value(u,key);return value is IEnumerable list&&value is not string?list.Cast<object>():value is null?[]:[value];}
    private static int[] Numbers(Unit u,string key)=>Values(u,key).Select(v=>(int)Math.Round(double.Parse(Link(v),CultureInfo.InvariantCulture))).ToArray();
    private static string Link(object? value)
    {
        if(value is null)return "";
        if(value is Token token)return token.ToString();
        var property=value.GetType().GetProperty("Value");
        if(property is not null)return Convert.ToString(property.GetValue(value),CultureInfo.InvariantCulture)??"";
        string s=Convert.ToString(value,CultureInfo.InvariantCulture)??"";
        var m=Regex.Match(s,@"Value = ([^ }]+)");
        return m.Success?m.Groups[1].Value:s.Trim('"');
    }
}
