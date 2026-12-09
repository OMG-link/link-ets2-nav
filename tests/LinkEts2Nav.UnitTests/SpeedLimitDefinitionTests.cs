using System.Text;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
public sealed class SpeedLimitDefinitionTests
{
    private static void SetRoadCountry(Road road,byte country=35)
    {
        road.Node.ForwardItem=road;road.Node.ForwardCountry=country;
        road.ForwardNode.BackwardItem=road;road.ForwardNode.BackwardCountry=country;
    }
    private static string Format(string text) => System.Text.RegularExpressions.Regex.Replace(text.Replace("{","{\\n").Replace("}","\\n}"), @"([a-z_]+(?:\[\])?):", "\\n$1:").Replace("\\n","\n");
    private sealed class Fs : IFileSystem
    {
        public Dictionary<string,string> Files=new()
        {
            ["/def/world/traffic_rules.sii"]="""SiiNunit { traffic_rule_data : traffic_rule.limit_60 { rule: speed_limit num_params[]: 60 } }""",
            ["/def/world/traffic_lane.sii"]="""SiiNunit { traffic_lane_data : traffic_lane.road.local { speed_class: local_road } }""",
            ["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_left[]: traffic_lane.road.local lanes_right[]: traffic_lane.road.local } }""",
            ["/def/world/sign.test.sii"]="""SiiNunit { sign_model : sign.test { traffic_rule: traffic_rule.limit_60 } }""",
            ["/def/city.sii"]="""SiiNunit { city_data : city.test { country: norway } }""",
            ["/def/country.sii"]="""SiiNunit { country_data : country.data.norway { country_id: 35 } }""",
            ["/def/country/norway/speed_limits.sii"]="""SiiNunit { country_speed_limit : .speed_limit.truck { vehicle_speed_class: truck lane_speed_class[]: local_road limit[]: 80 urban_limit[]: 50 max_limit[]: 80 } }"""
        };
        public char DirectorySeparator=>'/';
        public bool FileExists(string p)=>Files.ContainsKey(p);
        public bool DirectoryExists(string p)=>Files.Keys.Any(k=>k.StartsWith(p.TrimEnd('/')+"/"));
        public IList<string> GetFiles(string p)=>Files.Keys.Where(k=>GetParent(k).TrimEnd('/')==p.TrimEnd('/')).ToArray();
        public byte[] ReadAllBytes(string p)=>Encoding.UTF8.GetBytes(Format(Files[p]));
        public string ReadAllText(string p)=>Format(Files[p]);
        public string ReadAllText(string p,Encoding encoding)=>Format(Files[p]);
        public Stream Open(string p)=>new MemoryStream(ReadAllBytes(p));
        public string GetParent(string p)=>p[..(p.LastIndexOf('/')+1)];
    }
    [Theory]
    [InlineData(false,true,true)]
    [InlineData(false,false,false)]
    [InlineData(true,true,true)]
    [InlineData(true,false,false)]
    public void OrderedLanePlayerPermissionsRespectTrafficSideAndDirection(bool leftHand,bool forward,bool firstAllowed)
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_rules.sii"]="""SiiNunit { traffic_rule_data : traffic_rule.closed { rule: actor_access num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 0 } traffic_rule_data : traffic_rule.open { rule: actor_access num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 1 } }""";
        fs.Files["/def/world/traffic_lane.sii"]="""SiiNunit { traffic_lane_data : traffic_lane.closed { speed_class: local_road traffic_rules[]: traffic_rule.closed } traffic_lane_data : traffic_lane.open { speed_class: local_road traffic_rules[]: traffic_rule.open } }""";
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_left[]: traffic_lane.closed lanes_left[]: traffic_lane.open lanes_right[]: traffic_lane.open lanes_right[]: traffic_lane.closed } }""";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(100,0,0),"un11");road.LeftHandTraffic=leftHand;
        Assert.Equal(new bool?[]{firstAllowed,!firstAllowed},new SpeedLimitDefinitionReader(fs).RoadLanePlayerAccess(road,forward));
    }
    [Fact]
    public void VariantDisagreementRetainsUnknownPerLaneInsteadOfBanningIt()
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_rules.sii"]="""SiiNunit { traffic_rule_data : traffic_rule.closed { rule: actor_access num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 0 } }""";
        fs.Files["/def/world/traffic_lane.sii"]="""SiiNunit { traffic_lane_data : traffic_lane.closed { speed_class: local_road traffic_rules[]: traffic_rule.closed } traffic_lane_data : traffic_lane.open { speed_class: local_road } }""";
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lane_variant_default: local_road lane_variants[]: .a lane_variants[]: .b } road_template_variant : .a { lane_variant: local_road lanes_right[]: traffic_lane.closed lanes_right[]: traffic_lane.open } road_template_variant : .b { lane_variant: local_road lanes_right[]: traffic_lane.open lanes_right[]: traffic_lane.closed } }""";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(100,0,0),"un11");
        Assert.Equal(new bool?[]{null,null},new SpeedLimitDefinitionReader(fs).RoadLanePlayerAccess(road,true));
    }

    private static Fs VariantDefinitions()
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_lane.sii"]="""SiiNunit { traffic_lane_data : traffic_lane.local { speed_class: local_road } traffic_lane_data : traffic_lane.motor { speed_class: motorway } traffic_lane_data : traffic_lane.express { speed_class: expressway } }""";
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lane_variant_default: local_road lanes_left[]: traffic_lane.local lanes_right[]: traffic_lane.local lane_variants[]: .motor lane_variants[]: .special lane_variants[]: .express } road_template_variant : .motor { lane_variant: motorway lanes_left[]: traffic_lane.motor lanes_right[]: traffic_lane.motor } road_template_variant : .special { lane_variant: motorway model_variants[]: bus lanes_left[]: traffic_lane.express lanes_right[]: traffic_lane.express } road_template_variant : .express { lane_variant: expressway lanes_left[]: traffic_lane.express lanes_right[]: traffic_lane.express } }""";
        return fs;
    }

    [Theory]
    [InlineData("ml1","Patreksfjörður")]
    [InlineData("other",null)]
    public void CityNameComesFromTheBoundTextObjectRatherThanArbitraryTemplateAttributes(string area,string? expected)
    {
        var fs=new Fs();
        fs.Files["/def/world/sign.test.sii"]="""SiiNunit { sign_model : sign.test { traffic_rule: traffic_rule.urban_start } }""";
        fs.Files["/def/sign/templates.sii"]="""SiiNunit { sign_template : sign_templ.city { path: "/def/sign/template/city.sii" } }""";
        fs.Files["/def/sign/boards.sii"]="""SiiNunit { sign_board : sign_board.city { path: "/def/sign/board/city.sii" } }""";
        fs.Files["/def/sign/template/city.sii"]="""SiiNunit { sign_template_board_binding : .binding { area_name: ml1 linked_board: sign_board.city } }""";
        fs.Files["/def/sign/board/city.sii"]="""SiiNunit { sign_template_text : .label { id: 4284350462 text: "Name" } }""";
        var map=new TruckLib.ScsMap.Map();var sign=TruckLib.ScsMap.Sign.Add(map,new(50,0,-2),"test");
        sign.SignTemplate="sign_templ.city";
        sign.SignOverrides=[new SignOverride{Id=4284350462,AreaName=area,Attributes=[
            new SignOverrideAttribute<string>{Index=0,Value="Patreksfjörður"},
            new SignOverrideAttribute<float>{Index=8,Value=.005f}]}];
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.Equal(expected,Assert.Single(data.Signs).CityName);
    }

    [Theory]
    [InlineData("traffic_rule.urban_start",false,true)]
    [InlineData("traffic_rule.urban_end",false,false)]
    [InlineData("traffic_rule.limit_60",true,null)]
    public void EditableCityNameDoesNotInvalidateAFixedModelUrbanRule(string rule,bool uncertain,bool? urban)
    {
        var fs=new Fs();
        fs.Files["/def/world/sign.test.sii"]="SiiNunit { sign_model : sign.test { traffic_rule: "+rule+" } }";
        var map=new TruckLib.ScsMap.Map();
        var sign=TruckLib.ScsMap.Sign.Add(map,new(50,0,-2),"test");
        sign.SignTemplate="sign_templ.editable_city_name";
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        var parsed=Assert.Single(data.Signs);
        Assert.Equal(uncertain,parsed.TemplateOverride);Assert.Equal(urban,parsed.Action.Urban);
        Assert.False(parsed.Action.Unsupported);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void CompoundAndFlatUrbanBoardsUseTheSameWorldCoordinatesAndIdentity(bool nested)
    {
        var fs=new Fs();fs.Files["/def/world/sign.test.sii"]="""SiiNunit { sign_model : sign.test { traffic_rule: traffic_rule.urban_start } }""";
        var map=new TruckLib.ScsMap.Map();IItemContainer owner=map;
        if(nested)owner=Compound.Add(Compound.Add(map,new(10,0,20)),new(50,0,60));
        var sign=Sign.Add(owner,new(200,5,300),"test");var parent=sign.Node.Parent;
        if(nested)map.MapItems[sign.Uid]=sign; // A second host view must not duplicate the same child.
        var parsed=Assert.Single(new SpeedLimitDefinitionReader(fs).Build(map).Signs);
        Assert.Equal(sign.Uid.ToString("X16"),parsed.Id);Assert.Equal(sign.Node.Position,parsed.Position);
        Assert.True(parsed.Action.Urban);Assert.Same(parent,sign.Node.Parent);
    }

    [Theory]
    [InlineData("traffic_rule.city_end_70",false,0)]
    [InlineData("traffic_rule.city_end_70",true,1)]
    [InlineData("traffic_rule.limit_60",true,0)]
    [InlineData("",true,0)]
    public void ACombinedCityEndAndSpeedRuleRequiresTheActualMatchingTemplate(string templateRule,bool uncertain,int dynamicAttributes)
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_rules.sii"]="""SiiNunit { traffic_rule_data : traffic_rule.limit_60 { rule: speed_limit num_params[]: 60 } traffic_rule_data : traffic_rule.limit_70 { rule: speed_limit num_params[]: 70 } traffic_rule_data : traffic_rule.city_end_70 { additional_rules[]: traffic_rule.urban_end additional_rules[]: traffic_rule.limit_70 } }""";
        fs.Files["/def/world/sign.test.sii"]="""SiiNunit { sign_model : sign.test { traffic_rule: traffic_rule.city_end_70 } }""";
        fs.Files["/def/sign/templates.sii"]="""SiiNunit { sign_template : sign_templ.city { path: "/def/sign/template/city.sii" } }""";
        fs.Files["/def/sign/template/city.sii"]="SiiNunit { sign_template : .template { traffic_rule: "+(templateRule.Length>0?templateRule:"null")+" dynamic_attributes: "+dynamicAttributes+" } }";
        var map=new TruckLib.ScsMap.Map();var compound=Compound.Add(map,new(50,0,0));
        var sign=Sign.Add(compound,new(50,0,-2),"test");sign.SignTemplate="sign_templ.city";
        var parsed=Assert.Single(new SpeedLimitDefinitionReader(fs).Build(map).Signs);
        Assert.False(parsed.Action.Urban);Assert.Equal(70,parsed.Action.SetKph);Assert.True(parsed.Action.Reset);
        Assert.Equal(uncertain,parsed.TemplateOverride);Assert.False(parsed.Action.Unsupported);
    }

    [Theory]
    [InlineData(true,true,true)]
    [InlineData(true,false,false)]
    [InlineData(false,false,false)]
    public void SingleTrackIsReadFromActualRulesOnBothDirections(bool left,bool right,bool expected)
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_rules.sii"]="""SiiNunit { traffic_rule_data : traffic_rule.shared { rule: single_track } }""";
        fs.Files["/def/world/traffic_lane.sii"]="""SiiNunit { traffic_lane_data : traffic_lane.shared { speed_class: local_road traffic_rules[]: traffic_rule.shared } traffic_lane_data : traffic_lane.normal { speed_class: local_road } }""";
        fs.Files["/def/world/road_look.sii"]=Format("SiiNunit { road_look : road.un11 { lanes_left[]: traffic_lane."+(left?"shared":"normal")+" lanes_right[]: traffic_lane."+(right?"shared":"normal")+" } }");
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(50,0,0),default);road.RoadType="un11";
        var metadata=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken).Roads[road.Uid];
        Assert.Equal(expected,metadata.SingleTrack);
        Assert.Equal("local_road",metadata.SpeedClass);
    }

    [Theory]
    [InlineData("local_road","broken","warn","local_road")]
    [InlineData("motorway","","unlisted","motorway")]
    [InlineData("motorway","","bus",null)]
    [InlineData("motorway","bus","",null)]
    [InlineData("motorway","bus","bus","expressway")]
    public void ModelOverridesRequireAgreementInsteadOfRejectingAllOverrides(string traffic,string model,string overlay,string? expected)
    {
        var map=new TruckLib.ScsMap.Map();
        var road=Road.Add(map,new(0,0,0),new(200,0,0),default);road.RoadType="un11";
        road.Right.TrafficRule=traffic;road.Right.Variant=model;
        road.Right.VariantOverrides.Add(new(overlay,0,5));
        var data=new SpeedLimitDefinitionReader(VariantDefinitions()).Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Error);
        var metadata=data.Roads[road.Uid];
        Assert.Equal(expected,metadata.ClassFor(metadata.Geometry));
        Assert.Equal("local_road",metadata.ClassFor(metadata.Geometry with {
            StartNodeUid=metadata.Geometry.EndNodeUid,EndNodeUid=metadata.Geometry.StartNodeUid }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GameDataPublishesOneRoadCenterlineWithIndependentDirectedLayout(bool shown)
    {
        var fs = new Fs();
        fs.Files["/def/world/traffic_rules.sii"] = """
            SiiNunit {
              traffic_rule_data : traffic_rule.open {
                rule: actor_access
                num_params[]: 1
                num_params[]: 1
                num_params[]: 1
                num_params[]: 1
                num_params[]: 1
              }
            }
            """;
        fs.Files["/def/world/traffic_lane.sii"] = """
            SiiNunit {
              traffic_lane_data : traffic_lane.local { speed_class: local_road traffic_rules[]: traffic_rule.open }
              traffic_lane_data : traffic_lane.fast { speed_class: motorway }
            }
            """;
        fs.Files["/def/world/road_look.sii"] = """
            SiiNunit {
              road_look : road.un11 {
                road_offset: 1
                lanes_left[]: traffic_lane.local
                lanes_right[]: traffic_lane.local
                lane_offsets_right[]: (8, 0)
                lane_offsets_right[]: (9, 0)
              }
            }
            """;
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, new(0, 0, 0), new(100, 0, 0), default);
        road.RoadType = "un11";
        road.ShowInUiMap = shown;
        road.Right.TrafficRule = "motorway";
        using var data = new GameDataManager(fs, map: map);

        var navigation = Assert.IsType<RoadNavigationData>(data.GetRoadNavigation(road.Uid));
        Assert.Same(navigation, data.GetRoadNavigation(road.Uid));
        Assert.Same(road, navigation.Road);
        Assert.Same(navigation.Points, navigation.Forward.Points);
        Assert.Equal(navigation.Points.Reverse(), navigation.Backward.Points);
        Assert.Equal("motorway", navigation.Forward.SpeedClass);
        Assert.Equal("local_road", navigation.Backward.SpeedClass);
        Assert.Equal(RoadLaneSource.SpeedClassCompatibility, navigation.Forward.LaneSource);
        Assert.Null(data.SpeedLimits.RoadTrafficDirections(road).Forward);
        Assert.Null(data.SpeedLimits.RoadLanePlayerAccess(road, forward: true));
        Assert.Equal(new bool?[] { true }, navigation.Forward.LanePlayerAccess);
        var sampled = Assert.Single(RandomRouteSampler.RoadTraversals(navigation), step => step.From == road.Node.Uid);
        Assert.Equal((0, 0, road.ForwardNode.Uid), (sampled.Entry, sampled.Exit, sampled.To));
        Assert.True(navigation.Forward.OffsetFallback);
        Assert.Equal([3.25], navigation.Forward.LaneCenterOffsets);
        Assert.Equal([-3.25], navigation.Backward.LaneCenterOffsets);
        Assert.Equal(6.5, navigation.LaneWidth);
        Assert.Equal(new RoadLaneRange(0, 6.5), navigation.Forward.Range);
        Assert.Equal(new RoadLaneRange(-6.5, 0), navigation.Backward.Range);

        road.Right.TrafficRule = default;
        Assert.True(data.SpeedLimits.RoadPlayerAccess(road, forward: true));
    }

    [Fact]
    public void RandomRouteCannotCrossAForbiddenLaneOrDriveAgainstAOneWayRoad()
    {
        var fs = new Fs();
        fs.Files["/def/world/traffic_rules.sii"] = """
            SiiNunit { traffic_rule_data : traffic_rule.closed {
                rule: actor_access
                num_params[]: 1
                num_params[]: 1
                num_params[]: 1
                num_params[]: 1
                num_params[]: 0
            } }
            """;
        fs.Files["/def/world/traffic_lane.sii"] = """
            SiiNunit {
                traffic_lane_data : traffic_lane.road.local { speed_class: local_road }
                traffic_lane_data : traffic_lane.closed { speed_class: local_road traffic_rules[]: traffic_rule.closed }
            }
            """;
        fs.Files["/def/world/road_look.sii"] = """
            SiiNunit { road_look : road.un11 {
                lanes_right[]: traffic_lane.road.local
                lanes_right[]: traffic_lane.closed
                lanes_right[]: traffic_lane.road.local
                lanes_right[]: traffic_lane.road.local
            } }
            """;
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, new(0, 0, 0), new(100, 0, 0), "un11");
        using var data = new GameDataManager(fs, map: map);
        var navigation = data.GetRoadNavigation(road.Uid)!;
        Assert.Equal(new bool?[] { null, false, null, null }, navigation.Forward.LanePlayerAccess);
        var sampled = RandomRouteSampler.RoadTraversals(navigation).ToArray();
        Assert.All(sampled, step => Assert.Equal(road.Node.Uid, step.From));
        Assert.Equal(new[] { (0, 0), (2, 2), (2, 3), (3, 2), (3, 3) },
            sampled.Select(step => (step.Entry, step.Exit)));
    }

    [Theory]
    [InlineData(true, false, 0, 0, 2.25, 2.25)]
    [InlineData(false, false, 0, 0, -2.25, -2.25)]
    [InlineData(true, false, 0, 1, 2.25, 6.75)]
    [InlineData(true, true, 0, 1, -6.75, -2.25)]
    public void RandomRouteRoadReplayFollowsTheSampledLaneOrders(bool forward, bool leftHandTraffic,
        int entry, int exit, double startZ, double endZ)
    {
        var fs = new Fs();
        fs.Files["/def/world/road_look.sii"] = """
            SiiNunit { road_look : road.un11 {
                lanes_left[]: traffic_lane.road.local
                lanes_left[]: traffic_lane.road.local
                lanes_right[]: traffic_lane.road.local
                lanes_right[]: traffic_lane.road.local
            } }
            """;
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, new(0, 0, 0), new(100, 0, 0), default);
        road.RoadType = "un11";
        road.LeftHandTraffic = leftHandTraffic;
        using var data = new GameDataManager(fs, map: map);
        var step = new RandomRouteStep(road.Uid, (forward ? road.Node : road.ForwardNode).Uid,
            (forward ? road.ForwardNode : road.Node).Uid, entry, exit, 2, 2, road.Length, road, null);
        var lane = RandomRouteAudit.RoadReplayLine(step, data.GetRoadNavigation(road.Uid)!);

        Assert.Equal(startZ, lane.At(0).Z, 3);
        Assert.Equal(endZ, lane.At(lane.Length).Z, 3);
        Assert.Equal((startZ + endZ) / 2, lane.At(lane.Length / 2).Z, 3);
        Assert.Equal(forward ? 1 : -1, Math.Sign(lane.Heading(lane.Length / 2).X));
    }

    [Fact]
    public void DeclaredModelMismatchDoesNotUseItsTrafficRuleAsSpeedClass()
    {
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, new(0, 0, 0), new(100, 0, 0), default);
        road.RoadType = "un11";
        road.Right.TrafficRule = "motorway";
        road.Right.Variant = "wrong_model";
        var fs = VariantDefinitions();
        fs.Files["/def/world/road_look.sii"] = fs.Files["/def/world/road_look.sii"]
            .Replace("lane_variant: motorway lanes_left[]", "lane_variant: motorway model_variants[]: default lanes_left[]", StringComparison.Ordinal);
        using var data = new GameDataManager(fs, map: map);
        var direction = data.GetRoadNavigation(road.Uid)!.Forward;
        Assert.Equal(RoadLaneSource.ModelMismatch, direction.LaneSource);
        Assert.Null(direction.SpeedClass);
    }

    [Fact]
    public void PreparedJourneyCategoryLimitUsesCountryRuralMaximumWithoutAreaOrSigns()
    {
        var fs=new Fs();
        fs.Files["/def/country/norway/speed_limits.sii"]="""SiiNunit { country_speed_limit : .speed_limit.truck { vehicle_speed_class: truck lane_speed_class[]: local_road limit[]: 90 urban_limit[]: 30 max_limit[]: 80 } }""";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(1000,0,0),default);road.RoadType="un11";
        road.Node.IsCountryBorder=true;SetRoadCountry(road);
        var reader=new SpeedLimitDefinitionReader(fs);
        Assert.Null(reader.RoadCategoryLimit(road,true).Kph);
        reader.PrepareHost(map,TestContext.Current.CancellationToken);
        Assert.Equal(80,reader.RoadCategoryLimit(road,true).Kph);
        Assert.Equal(80,reader.RoadCategoryLimit(road,false).Kph);
    }

    [Fact]
    public void PreparedJourneyCategoryDefaultsOnlyMissingSlowRoad()
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_lane.sii"]="""SiiNunit { traffic_lane_data : traffic_lane.road.local { speed_class: slow_road } }""";
        fs.Files["/def/country/norway/speed_limits.sii"]="SiiNunit {}";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(100,0,0),default);road.RoadType="un11";
        road.Node.IsCountryBorder=true;SetRoadCountry(road);
        var reader=new SpeedLimitDefinitionReader(fs);reader.PrepareHost(map,TestContext.Current.CancellationToken);
        var result=reader.RoadCategoryLimit(road,true);
        Assert.Equal(30,result.Kph);Assert.Contains(TruckSpeedLimitRules.DefaultReason,result.Reason);
    }

    [Theory]
    [InlineData("motorway","","motorway")]
    [InlineData("expressway","","expressway")]
    [InlineData("motorway","bus","expressway")]
    [InlineData("","","local_road")]
    [InlineData("missing","",null)]
    public void LaneVariantAndModelVariantSelectActualClass(string variant,string model,string? expected)
    {
        var map=new TruckLib.ScsMap.Map();
        var road=Road.Add(map,new(0,0,0),new(1000,0,0),default);road.RoadType="un11";
        road.Right.TrafficRule=variant;road.Right.Variant=model;
        var data=new SpeedLimitDefinitionReader(VariantDefinitions()).Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Error);
        var metadata=data.Roads[road.Uid];
        Assert.Equal(expected,metadata.ClassFor(metadata.Geometry));
        Assert.Equal("local_road",metadata.ClassFor(metadata.Geometry with {
            StartNodeUid=metadata.Geometry.EndNodeUid,EndNodeUid=metadata.Geometry.StartNodeUid }));
    }

    [Fact]
    public void MissingLaneReferenceDoesNotSilentlyUseOtherLanes()
    {
        var fs=VariantDefinitions();
        fs.Files["/def/world/road_look.sii"]=fs.Files["/def/world/road_look.sii"].Replace(
            "lanes_right[]: traffic_lane.motor", "lanes_right[]: traffic_lane.motor lanes_right[]: traffic_lane.missing");
        var map=new TruckLib.ScsMap.Map();
        var road=Road.Add(map,new(0,0,0),new(1000,0,0),default);road.RoadType="un11";
        road.Right.TrafficRule="motorway";
        var reader=new SpeedLimitDefinitionReader(fs);
        var data=reader.Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Error);
        Assert.Null(data.Roads[road.Uid].ClassFor(data.Roads[road.Uid].Geometry));
        Assert.Null(reader.RoadTrafficDirections(road).Forward);
    }

    [Theory]
    [InlineData("tram express express","expressway")]
    [InlineData("tram",null)]
    [InlineData("tram local express",null)]
    [InlineData("tram missing express",null)]
    public void SpeedClassExcludesOnlyLanesThatExplicitlyForbidThePlayer(string layout,string? expected)
    {
        var fs=PlayerAccessDefinitions();
        string lanes=string.Join(" ",layout.Split(' ').Select(l=>"lanes_right[]: traffic_lane."+l));
        fs.Files["/def/world/road_look.sii"]=Format("SiiNunit { road_look : road.un11 { "+lanes+" } }");
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(100,0,0),default);road.RoadType="un11";
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Error);
        Assert.Equal(expected,data.Roads[road.Uid].ClassFor(data.Roads[road.Uid].Geometry));
    }

    [Theory]
    [InlineData("traffic_rule.wrapper","expressway")]
    [InlineData("traffic_rule.tram traffic_rules[]: traffic_rule.player_allowed",null)]
    [InlineData("traffic_rule.tram traffic_rules[]: traffic_rule.missing",null)]
    [InlineData("traffic_rule.tram traffic_rules[]: traffic_rule.player_unspecified",null)]
    public void UncertainOrConflictingPlayerFlagsDoNotHideALane(string rules,string? expected)
    {
        var fs=PlayerAccessDefinitions();
        fs.Files["/def/world/traffic_lane.sii"]=fs.Files["/def/world/traffic_lane.sii"].Replace("traffic_rules[]: traffic_rule.tram", "traffic_rules[]: "+rules);
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_right[]: traffic_lane.tram lanes_right[]: traffic_lane.express } }""";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(100,0,0),default);road.RoadType="un11";
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Error);
        Assert.Equal(expected,data.Roads[road.Uid].ClassFor(data.Roads[road.Uid].Geometry));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DedicatedTramAccessIsDirectionalAndUnknownNormalLanesRemainOpen(bool leftHand)
    {
        var fs=PlayerAccessDefinitions();
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_left[]: traffic_lane.tram lanes_right[]: traffic_lane.express } }""";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(100,0,0),default);road.RoadType="un11";road.LeftHandTraffic=leftHand;
        var reader=new SpeedLimitDefinitionReader(fs);
        Assert.False(reader.RoadPlayerAccess(road,leftHand));
        Assert.Null(reader.RoadPlayerAccess(road,!leftHand));
        road.RoadType="not_defined";
        Assert.Null(reader.RoadPlayerAccess(road,true));Assert.Null(reader.RoadPlayerAccess(road,false));
    }
    [Fact]
    public void SharedTramAndNoAiRulesDoNotForbidPlayerTraffic()
    {
        var fs=PlayerAccessDefinitions();
        fs.Files["/def/world/traffic_lane.sii"]="""SiiNunit { traffic_lane_data : traffic_lane.tram { speed_class: rail_tram traffic_rules[]: traffic_rule.tram } traffic_lane_data : traffic_lane.shared { speed_class: local_road traffic_rules[]: traffic_rule.player_unspecified } traffic_lane_data : traffic_lane.slow { speed_class: slow_road } }""";
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_left[]: traffic_lane.slow lanes_right[]: traffic_lane.tram lanes_right[]: traffic_lane.shared } }""";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(100,0,0),default);road.RoadType="un11";
        var reader=new SpeedLimitDefinitionReader(fs);
        Assert.Null(reader.RoadPlayerAccess(road,true));Assert.Null(reader.RoadPlayerAccess(road,false));
        Assert.Null(reader.RulePlayerAccess("player_unspecified"));Assert.False(reader.RulePlayerAccess("tram"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NativePrefabOriginKeepsTheForbiddenRoadOnItsOwnInterface(int origin)
    {
        var fs=PlayerAccessDefinitions();
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_left[]: traffic_lane.tram lanes_right[]: traffic_lane.tram } }""";
        var map=new TruckLib.ScsMap.Map();var rail=Road.Add(map,new(10,0,-4),new(20,0,-4),default);rail.RoadType="un11";
        var descriptor=new TruckLib.Models.Ppd.PrefabDescriptor
        {
            Nodes=[new(){InputLines=[0,1],OutputLines=[]},new(){InputLines=[],OutputLines=[0]},new(){InputLines=[],OutputLines=[1]}],
            NavCurves=[new(){Length=10},new(){Length=10}]
        };
        var prefab=new Prefab{Nodes=[new Node{Uid=100},rail.Node,new Node{Uid=300}]};
        if(origin>0)prefab.ChangeOrigin((ushort)origin);
        var projection=PrefabPlayerAccess.Build(prefab,descriptor,new SpeedLimitDefinitionReader(fs));
        Assert.Equal(new[]{false,true},projection.AllowedCurves);
    }

    [Fact]
    public void HostUnresolvedRoadReferenceUsesSupplementedMapByUidWithoutMutation()
    {
        var fs=PlayerAccessDefinitions();
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_left[]: traffic_lane.tram lanes_right[]: traffic_lane.tram } }""";
        var supplement=new TruckLib.ScsMap.Map();var rail=Road.Add(supplement,new(10,0,-4),new(20,0,-4),default);rail.RoadType="un11";
        var node=rail.Node;node.ForwardItem=(IMapObject)Activator.CreateInstance(typeof(MapItem).Assembly.GetTypes().Single(t=>t.Name=="UnresolvedItem"),rail.Uid)!;
        var prefab=new Prefab{Uid=999,Nodes=[new Node{Uid=100},node,new Node{Uid=300}]};
        ((Node)node).BackwardItem=prefab;
        var host=new TruckLib.ScsMap.Map();host.Nodes.Add(node.Uid,node);host.MapItems.Add(prefab.Uid,prefab);
        var descriptor=new TruckLib.Models.Ppd.PrefabDescriptor
        {
            Nodes=[new(){InputLines=[0,1],OutputLines=[]},new(){InputLines=[],OutputLines=[0]},new(){InputLines=[],OutputLines=[1]}],
            NavCurves=[new(){Length=10},new(){Length=10}]
        };
        using var data=new GameDataManager(fs,map:host);data.Map.Publish(supplement);
        var reader=new SpeedLimitDefinitionReader(data);
        Assert.Same(descriptor,PrefabPlayerAccess.Build(prefab,descriptor,reader).Descriptor);
        var projected=PrefabPlayerAccess.Build(prefab,descriptor,reader,data.Map);
        Assert.Equal(new[]{false,true},projected.AllowedCurves);
        Assert.Equal("UnresolvedItem",node.ForwardItem!.GetType().Name);
    }

    private static Fs PlayerAccessDefinitions()
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_rules.sii"]="""
            SiiNunit {
            traffic_rule_data : traffic_rule.tram { rule: actor_access num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 1 num_params[]: 0 str_params[]: rail_tram }
            traffic_rule_data : traffic_rule.player_allowed { rule: actor_access num_params[]: 1 num_params[]: 0 num_params[]: 1 num_params[]: 1 num_params[]: 1 }
            traffic_rule_data : traffic_rule.player_unspecified { rule: actor_access num_params[]: 1 num_params[]: 0 str_params[]: road }
            traffic_rule_data : traffic_rule.wrapper { additional_rules[]: traffic_rule.tram }
            }
            """;
        fs.Files["/def/world/traffic_lane.sii"]="""
            SiiNunit {
            traffic_lane_data : traffic_lane.tram { speed_class: rail_tram traffic_rules[]: traffic_rule.tram }
            traffic_lane_data : traffic_lane.express { speed_class: expressway }
            traffic_lane_data : traffic_lane.local { speed_class: local_road }
            }
            """;
        return fs;
    }

    [Fact]
    public void PreparingHostAndWindowDoesNotQueryUnrelatedZeroCountryRoads()
    {
        var map=new TruckLib.ScsMap.Map();
        var invalid=Road.Add(map,new(0,0,0),new(100,0,0),"un11");
        var valid=Road.Add(map,new(200,0,0),new(300,0,0),"un11");SetRoadCountry(valid);
        var reader=new SpeedLimitDefinitionReader(new Fs());
        reader.PrepareHost(map,TestContext.Current.CancellationToken);
        var data=reader.Build(map,TestContext.Current.CancellationToken);
        Assert.Equal(80,reader.RoadCategoryLimit(valid,true).Kph);
        Assert.Equal("norway",data.Roads[valid.Uid].QueryCountry().Value);
        Assert.Equal(60,reader.RoadCategoryLimit(invalid,true).Kph);
        Assert.IsType<UndeterminedRoadCountry>(data.Roads[invalid.Uid].QueryCountry().Issue);
    }

    [Fact]
    public void NearbyRoadUsesItsOwnEndpointEvidenceIndependentlyOfHostBorders()
    {
        var host = new TruckLib.ScsMap.Map();
        var first=Road.Add(host,new(0,0,0),new(1000,0,0),default);
        var next=first.Append(new(2000,0,0));
        first.RoadType=next.RoadType="un11";
        first.Node.IsCountryBorder=true;
        first.Node.ForwardItem=first;
        first.Node.ForwardCountry=35;
        SetRoadCountry(next);
        var nearby=new TruckLib.ScsMap.Map();
        nearby.MapItems.Add(next.Uid,next);
        var reader=new SpeedLimitDefinitionReader(new Fs());
        var data=reader.Build(nearby,TestContext.Current.CancellationToken,host);
        Assert.Equal("norway",data.Roads[next.Uid].QueryCountry().Value);
        var empty=new TruckLib.ScsMap.Map();
        data=reader.Build(nearby,TestContext.Current.CancellationToken,empty);
        Assert.Equal("norway",data.Roads[next.Uid].QueryCountry().Value);
    }

    [Fact]
    public void MissingCityCountryIsUnknownRatherThanAScanFailure()
    {
        var fs=new Fs();
        fs.Files["/def/city.sii"]="""SiiNunit { city_data : city.test { } }""";
        var map=new TruckLib.ScsMap.Map();
        var road=Road.Add(map,new(0,0,0),new(1000,0,0),default);
        road.RoadType="un11";
        CityArea.Add(map,new(500,0,0),"test",1000,1000);
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Error);
        Assert.IsType<UndeterminedRoadCountry>(data.Roads[road.Uid].QueryCountry().Issue);
        Assert.Null(Assert.Single(data.Regions).Country);
    }
    [Fact]
    public void CountriesInOneWindowStayBoundToTheirOwnRoadComponents()
    {
        var fs=new Fs();
        fs.Files["/def/city.sii"]="""SiiNunit { city_data : city.test { country: norway } city_data : city.other { country: estonia } }""";
        fs.Files["/def/country.sii"]="""SiiNunit { country_data : country.data.norway { country_id: 35 } country_data : country.data.estonia { country_id: 22 } }""";
        var map=new TruckLib.ScsMap.Map();
        var first=Road.Add(map,new(0,0,0),new(1000,0,0),default); first.RoadType="un11";
        var other=Road.Add(map,new(10000,0,0),new(11000,0,0),default); other.RoadType="un11";
        SetRoadCountry(first);SetRoadCountry(other,22);
        CityArea.Add(map,new(500,0,0),"test",1000,1000);
        CityArea.Add(map,new(10500,0,0),"other",1000,1000);
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Country);
        Assert.Equal("norway",data.Roads[first.Uid].QueryCountry().Value);
        Assert.Equal("estonia",data.Roads[other.Uid].QueryCountry().Value);
    }

    [Fact]
    public void CountryIdDefinitionsResolveBorderEvidenceOutsideAnyCity()
    {
        var map=new TruckLib.ScsMap.Map();
        var road=Road.Add(map,new(0,0,0),new(1000,0,0),default); road.RoadType="un11";
        road.Node.IsCountryBorder=true;
        road.Node.ForwardItem=road;
        road.Node.ForwardCountry=35;
        road.ForwardNode.BackwardItem=road;road.ForwardNode.BackwardCountry=35;
        var data=new SpeedLimitDefinitionReader(new Fs()).Build(map,TestContext.Current.CancellationToken);
        Assert.Equal("norway",data.Roads[road.Uid].QueryCountry().Value);
    }

    [Fact]
    public void ParsesTokenCountryLaneClassAndSignSemantics()
    {
        var map=new TruckLib.ScsMap.Map();
        var road=Road.Add(map,new(0,0,0),new(1000,0,0),default);
        road.RoadType="un11";SetRoadCountry(road);
        CityArea.Add(map,new(500,0,0),"test",1000,1000);
        Sign.Add(map,new(400,0,5),"test");
        var data=new SpeedLimitDefinitionReader(new Fs()).Build(map,TestContext.Current.CancellationToken);
        Assert.Null(data.Error);
        Assert.Null(data.Country);
        Assert.Equal("norway",data.Roads[road.Uid].QueryCountry().Value);
        Assert.Equal("local_road",data.Roads[road.Uid].SpeedClass);
        Assert.Equal(50,data.Limits["norway/local_road"].Urban);
        Assert.Equal(60,Assert.Single(data.Signs).Action.SetKph);
    }

    [Fact]
    public void ActiveDirectoryModOverridesBaseTruckLimitsWithoutChangingGeometry()
    {
        string root=Path.Combine(Path.GetTempPath(),"nav-limit-mod-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root,"def/country/norway"));
        try
        {
            File.WriteAllText(Path.Combine(root,"def/country/norway/speed_limits.sii"),Format(
                """SiiNunit { country_speed_limit : .speed_limit.truck { vehicle_speed_class: truck lane_speed_class[]: local_road limit[]: 70 urban_limit[]: 40 max_limit[]: 70 } }"""));
            var map=new TruckLib.ScsMap.Map();
            CityArea.Add(map,new(0,0,0),"test",1000,1000);
            var data=new SpeedLimitDefinitionReader(new Fs(),[root]).Build(map,TestContext.Current.CancellationToken);
            Assert.Null(data.Error);
            Assert.Equal(40,data.Limits["norway/local_road"].Urban);
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void CityMembershipDoesNotSetUrbanLimitButTrafficAreaDoes()
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_rules.sii"]="""SiiNunit { traffic_rule_data : traffic_rule.urban_area { rule: lane str_params[]: urban_area str_params[]: area } traffic_rule_data : traffic_rule.city_area { additional_rules[]: traffic_rule.urban_area } }""";
        var map=new TruckLib.ScsMap.Map();
        var city=CityArea.Add(map,new(500,0,0),"test",1000,1000);
        city.Node.Rotation=System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY,.4f);
        TrafficArea.Add(map,[new(400,0,-50),new(600,0,-50),new(600,0,50),new(400,0,50)],"city_area");
        var regions=new SpeedLimitDefinitionReader(fs).ReadRegions(map);
        Assert.Equal(2,regions.Count);
        Assert.False(regions.Single(r=>r.Country=="norway").Urban);
        Assert.Single(regions,r=>r.Urban);
    }

    [Fact]
    public void ImplicitResetIsAnOperationNotAVehicleFilter()
    {
        var fs=new Fs();
        fs.Files["/def/world/traffic_rules.sii"]="""SiiNunit { traffic_rule_data : traffic_rule.impl_reset { rule: speed_limit num_params[]: 0 num_params[]: 1 str_params[]: implicit } }""";
        fs.Files["/def/world/sign.test.sii"]="""SiiNunit { sign_model : sign.test { traffic_rule: traffic_rule.impl_reset } }""";
        var map=new TruckLib.ScsMap.Map();Sign.Add(map,new(400,0,5),"test");
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(data.Signs).Action.Reset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptySideHasNoTrafficButMissingLaneMetadataIsNotTreatedAsAClosedLane(bool leftHand)
    {
        var fs=new Fs();
        fs.Files["/def/world/road_look.sii"]="""SiiNunit { road_look : road.un11 { lanes_right[]: traffic_lane.road.local } }""";
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,new(0,0,0),new(1000,0,0),default);
        road.RoadType="un11";road.LeftHandTraffic=leftHand;
        var data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.Equal(!leftHand,data.Roads[road.Uid].ForwardTraffic);
        Assert.Equal(leftHand,data.Roads[road.Uid].ReverseTraffic);
        var reader=new SpeedLimitDefinitionReader(fs);
        Assert.Equal((!leftHand,leftHand),(reader.RoadTrafficDirections(road).Forward!.Value,reader.RoadTrafficDirections(road).Reverse!.Value));
        road.RoadType="unresolved";
        data=new SpeedLimitDefinitionReader(fs).Build(map,TestContext.Current.CancellationToken);
        Assert.True(data.Roads[road.Uid].ForwardTraffic);Assert.True(data.Roads[road.Uid].ReverseTraffic);
        Assert.Null(reader.RoadTrafficDirections(road).Forward);Assert.Null(reader.RoadTrafficDirections(road).Reverse);
    }

}
