using System.Numerics;
using System.Buffers.Binary;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using TruckLib.Sii;
using NativeSignal=ETS2LA.Game.SDK.Semaphore;
using NativeType=ETS2LA.Game.SDK.SemaphoreType;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "TrafficRules")]
public sealed class TrafficLightDefinitionTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.Parse("2026-11-19T00:00:00Z");
    private static (TrafficSignalControl Control,NearbyMapSnapshot Map,NavigationDiagnostic Navigation) Fixture(
        SemaphoreType type, bool custom, bool secondVisual = true)
    {
        var descriptor=new PrefabDescriptor{Nodes=[new(){Position=Vector3.Zero},new(){Position=new(0,0,30)}],
            NavCurves=[new(){Length=10,SemaphoreId=4,StartRotation=Quaternion.Identity}],
            Semaphores=[new(){Type=type,SemaphoreId=4,Position=new(0,0,3),Rotation=Quaternion.Identity},
                new(){Type=secondVisual ? SemaphoreType.ModelOnly : SemaphoreType.TrafficLight,
                    SemaphoreId=4,Position=new(3,0,3),Rotation=Quaternion.Identity}]};
        var prefab=new Prefab{Uid=7,CustomSemaphores=custom,SemaphoreProfile="cr_1x1",
            Nodes=[new Node{Position=Vector3.Zero},new Node{Position=new(0,0,30)}]};
        var resolution = TrafficSignalMap.Resolve(prefab, "/test.ppd", descriptor, [new(0, ""), new(0, "")],
            Profiles(Profile("cr_1x1", [new LinkPointer("traffic_light")])), new Dictionary<byte, string>(), []);
        var control=Assert.Single(resolution.Curves);
        var map=new NearbyMapSnapshot(new(),[],[],[]){TrafficSignals=new([control])};
        var path=new PrefabLanePath(7,1,2,0,0,0,0,1,1,[0],[control.StopPoint,control.StopPoint+control.Forward*30],30);
        var navigation=new NavigationDiagnostic("test"){ReferenceLanes=[new("prefab:7:0",path,0)]};
        return(control,map,navigation);
    }
    private static NativeSignal Live(TrafficSignalLamp lamp,NativeType type,int id=1,float left=1,SignalPhase phase=SignalPhase.Red)
        =>new(){type=type,id=id,position=lamp.Position,
            rotation=new(lamp.Rotation.W,lamp.Rotation.X,lamp.Rotation.Y,lamp.Rotation.Z),state=(int)phase,time_remaining=left};
    private static GameDataSnapshot Data(TrafficSignalControl control,params NativeSignal[] signals)
    {
        var p=control.StopPoint-control.Forward*10;
        var heading=Math.Atan2(-control.Forward.X,-control.Forward.Z)/Math.Tau;
        return new(new(p.X,p.Y,p.Z,heading,0,100,true,false,1,Now),
            RouteSnapshot.Parse([new(1,100,1),new(2,0,0)],Now),RouteAvailability.Available,"s",true)
            {TrafficSignals=TrafficSignalAdapter.Copy(signals,Now)};
    }
    [Theory]
    [InlineData(SemaphoreType.UseProfile,false,true)]
    [InlineData(SemaphoreType.UseProfile,true,true)]
    [InlineData(SemaphoreType.ModelOnly,false,false)]
    [InlineData(SemaphoreType.BarrierAutomatic,false,false)]
    [InlineData(SemaphoreType.TrafficLight,true,true)]
    public void MapTypeAndSdkPoseBothGateBinding(SemaphoreType type,bool custom,bool binds)
    {
        var f=Fixture(type,custom);var binder=new TrafficSignalBinder();
        Assert.Null(binder.Match(Data(f.Control),f.Map,f.Navigation,RouteAvailability.Available, out _));
        var lamp = new TrafficSignalLamp(new(0, 0, 3), Quaternion.Identity);
        Assert.Equal(binds, binder.Match(Data(f.Control,Live(lamp,NativeType.TRAFFICLIGHT)),f.Map,f.Navigation,RouteAvailability.Available, out _) is not null);
        Assert.Null(binder.Match(Data(f.Control,Live(lamp,NativeType.GATE)),f.Map,f.Navigation,RouteAvailability.Available, out _));
        if(!binds)return;
        Assert.Single(f.Control.Lamps);
        // A gate at the same pose must not contaminate the matched traffic-light group's phase.
        Assert.NotNull(binder.Match(Data(f.Control,Live(lamp,NativeType.GATE,2,20,SignalPhase.Green),
            Live(lamp,NativeType.TRAFFICLIGHT)),f.Map,f.Navigation,RouteAvailability.Available,out _));
    }
    [Fact]
    public void PlayerProjectionExcludesForbiddenSignalCurvesWithoutChangingTheirLength()
    {
        var descriptor=new PrefabDescriptor
        {
            Nodes=[new(){Position=Vector3.Zero,InputLines=[0,1]},
                new(){Position=new(0,0,30),OutputLines=[0,1]}],
            NavCurves=[new(){Length=30,SemaphoreId=1,StartRotation=Quaternion.Identity},
                new(){Length=30,SemaphoreId=2,StartRotation=Quaternion.Identity}]
        };
        var prefab=new Prefab{Uid=7,Nodes=[new Node{Uid=10},new Node{Uid=20,Position=new(0,0,30)}]};
        var projection=PrefabPlayerAccess.Project(descriptor,[false,true]);

        Assert.Equal(30,projection.Descriptor.NavCurves[0].Length);
        var resolution = TrafficSignalMap.Resolve(prefab, "/test.ppd", descriptor, [], Profiles(),
            new Dictionary<byte, string>(), []);
        var map = TrafficSignalMap.ForPlayer([(resolution, projection)]);
        Assert.Equal(2, resolution.Curves.Count);
        Assert.All(resolution.Curves, curve => Assert.Equal(TrafficSignalKind.None, curve.Kind));
        Assert.Equal(1, map.Count);
        Assert.Null(map.Find(7, 0));
        Assert.NotNull(map.Find(7, 1));
        Assert.Same(resolution, map.FindPrefab(7));
    }

    [Fact]
    public void MultipleRealHeadsInAProfileGroupMustAgreeOnPhaseAndCountdown()
    {
        var f=Fixture(SemaphoreType.UseProfile,false,secondVisual:false);var a=f.Control.Lamps[0];var b=f.Control.Lamps[1];var binder=new TrafficSignalBinder();
        Assert.NotNull(binder.Match(Data(f.Control,Live(a,NativeType.TRAFFICLIGHT),Live(b,NativeType.TRAFFICLIGHT,2)),f.Map,f.Navigation,RouteAvailability.Available, out _));
        Assert.Null(binder.Match(Data(f.Control,Live(a,NativeType.TRAFFICLIGHT),Live(b,NativeType.TRAFFICLIGHT,2,1,SignalPhase.Green)),f.Map,f.Navigation,RouteAvailability.Available, out _));
        Assert.Null(binder.Match(Data(f.Control,Live(a,NativeType.TRAFFICLIGHT),Live(b,NativeType.TRAFFICLIGHT,2,1.5f)),f.Map,f.Navigation,RouteAvailability.Available, out _));
    }

    [Fact]
    public void ProfileLookupUsesLocalOverrideThenTheSameLocatorsOwnProfile()
    {
        var profiles = Profiles(Profile("override.spain", ["barrier_manual"]),
            Profile("override.croatia", ["model_only"]), Profile("generic", ["barrier_automatic"]),
            Profile("native", ["traffic_light_minor"]), Profile("native.russia", ["traffic_light_major"]));
        Assert.Equal("tr_sem_prof.override.croatia", profiles.Resolve("override", "native", "croatia", 0).Unit);
        Assert.Equal(SemaphoreType.BarrierAutomatic, profiles.Resolve("generic", "native", "croatia", 0).Type);
        Assert.Equal("tr_sem_prof.native", profiles.Resolve("override", "native", "albania", 0).Unit);
        var missing = profiles.Resolve("absent", "native", "russia", 0);
        Assert.Equal("tr_sem_prof.native.russia", missing.Unit);
        Assert.Equal("LocatorProfile", missing.Source);
    }

    [Fact]
    public void InheritedSlotsUseTheLastEntryAndKeepSynchronizationSeparateFromType()
    {
        var child = Profile("child");
        child.Attributes["inherited"] = new LinkPointer("tr_sem_prof.parent");
        child.Attributes["id_map"] = new object[] { 0, 0 };
        var parent = Profile("parent", ["traffic_light_minor", "model_only"]);
        parent.Attributes["id_map"] = new object[] { 0, 1, 1 };
        var profiles = Profiles(child, parent);

        var inherited = profiles.Resolve("child", "", null, 1);
        Assert.Equal("tr_sem_prof.parent", inherited.TypeUnit);
        Assert.Equal(1, inherited.TypeSlot);
        Assert.Equal(SemaphoreType.ModelOnly, inherited.Type);
        Assert.Equal(0u, inherited.SynchronizationGroup);
        Assert.Equal("tr_sem_prof.child", inherited.SynchronizationUnit);
        Assert.Equal(1u, profiles.Resolve("child", "", null, 2).SynchronizationGroup);
        Assert.Equal(1, profiles.Resolve("child", "", null, 7).TypeSlot);
        Assert.Null(profiles.Resolve("child", "", null, 7).SynchronizationGroup);
    }

    [Fact]
    public void ProfileOffsetMovesTheArraySlotAndSynchronizationTarget()
    {
        var unit = Profile("offset", ["barrier_distance", "model_only"]);
        unit.Attributes["id_offset"] = 4;
        unit.Attributes["id_map"] = new object[] { 0u, 0u };
        var resolved = Profiles(unit).Resolve("", "offset", null, 5);
        Assert.Equal(1, resolved.TypeSlot);
        Assert.Equal(SemaphoreType.ModelOnly, resolved.Type);
        Assert.Equal(4u, resolved.SynchronizationGroup);
    }

    [Fact]
    public void ExistingBrokenOverrideCannotFallThroughToLocatorProfile()
    {
        var child = Profile("broken");
        child.Attributes["inherited"] = new LinkPointer("tr_sem_prof.absent");
        var profiles = Profiles(child, Profile("bad_slot", [null, "traffic_light"]), Profile("bad_type", ["unknown"]),
            Profile("native", ["traffic_light"]));
        foreach (string name in new[] { "broken", "bad_slot", "bad_type" })
            Assert.Throws<InvalidDataException>(() => profiles.Resolve(name, "native", null, 0));
    }

    [Fact]
    public void TimingOnlyProfileRequiresNativeTrafficLightModelEvidence()
    {
        var unit = Profile("2ph");
        unit.Attributes["interval"] = new object[] { new Quaternion(2, 23, 2, 15) };
        var model = new Unit("tr_semaphore_model", "tr_sem_mdl.col_l_toll");
        model.Attributes["model_desc"] = "/model/traffic_light/semaphore_tollgate_01_left_poc.pmd";
        var profiles = new SemaphoreProfileIndex(new Dictionary<string, (Unit, string)> { [unit.Name] = (unit, "/profile.sii") },
            new Dictionary<string, (Unit, string)> { [model.Name] = (model, "/model.sii") });
        var resolved = profiles.Resolve("", "2ph", null, 1, "col_l_toll");
        Assert.Equal(SemaphoreType.TrafficLight, resolved.Type);
        Assert.Equal(model.Name, resolved.TimingModel?.Unit);
        Assert.Throws<InvalidDataException>(() => profiles.Resolve("", "2ph", null, 1, "missing"));
    }

    [Fact]
    public void MixedTollGroupAndSynchronizedCrossingKeepLocatorTypesAndIgnoreStandaloneGroups()
    {
        var crossing = Profile("crossing", ["barrier_distance", "model_only"]);
        crossing.Attributes["id_map"] = new object[] { 0, 0 };
        var prefab = new Prefab { Uid = 5, Nodes = [new Node(), new Node { Position = new(0, 0, 30) }] };
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new(), new() { Position = new(0, 0, 30) }],
            NavCurves = [new() { SemaphoreId = 0, StartRotation = Quaternion.Identity },
                new() { SemaphoreId = 1, StartRotation = Quaternion.Identity }],
            Semaphores =
            [
                new() { SemaphoreId = 0, Type = SemaphoreType.UseProfile, Profile = "crossing", Rotation = Quaternion.Identity },
                new() { SemaphoreId = 1, Type = SemaphoreType.UseProfile, Profile = "crossing", Rotation = Quaternion.Identity },
                new() { SemaphoreId = 0, Type = SemaphoreType.TrafficLight, Rotation = Quaternion.Identity },
                new() { SemaphoreId = uint.MaxValue, Type = SemaphoreType.TrafficLight, Rotation = Quaternion.Identity }
            ]
        };
        var resolved = TrafficSignalMap.Resolve(prefab, "/test.ppd", descriptor,
            [new(0, ""), new(0, ""), new(0, ""), new(0, "")], Profiles(crossing), new Dictionary<byte, string>(), []);
        Assert.Equal(TrafficSignalKind.ModelOnly, resolved.Locators[1].Kind);
        Assert.Equal(0u, resolved.Locators[1].Configuration?.SynchronizationGroup);
        Assert.Equal(TrafficSignalKind.TrafficLight | TrafficSignalKind.Barrier, resolved.Curves[0].Kind);
        Assert.Equal(new[] { 0, 2 }, resolved.Curves[1].ControllerLocators);
        Assert.Equal(new[] { 1 }, resolved.Curves[1].NativeLocators);
        Assert.Single(resolved.Curves[0].Lamps);
    }

    [Fact]
    public void SelectsNativeVariantAndReportsMappedRemoval()
    {
        var ppd = new byte[64 + 3 * 84];
        BinaryPrimitives.WriteInt32LittleEndian(ppd, 25);
        BinaryPrimitives.WriteInt32LittleEndian(ppd.AsSpan(60), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(ppd.AsSpan(64 + 84 + 72), 37);
        BinaryPrimitives.WriteUInt64LittleEndian(ppd.AsSpan(64 + 168 + 72), PrefabSignalLocators.VariantFlag | 37);
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new() { Position = Vector3.Zero }, new() { Position = new(0, 0, 30) }],
            NavCurves = Enumerable.Range(0, 3).Select(index => new NavCurve
                { SemaphoreId = index, StartRotation = Quaternion.Identity }).ToList(),
            Semaphores = Enumerable.Range(0, 3).Select(index => new TruckLib.Models.Ppd.Semaphore
            {
                SemaphoreId = (uint)index, Type = SemaphoreType.TrafficLight, Position = new(index * 10, 0, 3),
                Rotation = Quaternion.Identity
            }).ToList()
        };
        var prefab = new Prefab { Uid = 7, CustomSemaphores = true,
            SemaphoreProfile = new TruckLib.Token { Value = PrefabSignalLocators.VariantFlag | 37 },
            Nodes = [new Node(), new Node { Position = new(0, 0, 30) }] };
        var area = new LimitRegion("removed", [new(9, 0, 2), new(11, 0, 2), new(11, 0, 4), new(9, 0, 4)], 0, false);
        var resolution = TrafficSignalMap.Resolve(prefab, "/test.ppd", descriptor, PrefabSignalLocators.Read(ppd, 3),
            Profiles(), new Dictionary<byte, string>(), [area]);
        Assert.Equal(new[] { SignalLocatorState.OtherVariant, SignalLocatorState.Removed, SignalLocatorState.Active },
            resolution.Locators.Select(lamp => lamp.State));
        Assert.Equal("removed", resolution.Locators[1].RemovalArea);
        Assert.Equal(new[] { TrafficSignalKind.None, TrafficSignalKind.None, TrafficSignalKind.TrafficLight },
            resolution.Curves.Select(curve => curve.Kind));
    }

    private static Unit Profile(string name, object?[]? types = null)
    {
        var unit = new Unit("tr_semaphore_profile", "tr_sem_prof." + name);
        if (types is not null) unit.Attributes["type"] = types;
        return unit;
    }

    private static SemaphoreProfileIndex Profiles(params Unit[] units)
        => new(units.ToDictionary(unit => unit.Name, unit => (unit, "/def/world/semaphore_profile.sii")),
            new Dictionary<string, (Unit, string)>());
}
