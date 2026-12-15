using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
[Trait("Group", "MapData")]
public sealed class MapReadDeduplicationTests
{
    [Fact]
    public void ReadingNeighborRegionsKeepsThePublishedNavigationWindow()
    {
        string root=Path.Combine(Path.GetTempPath(),"limit-region-window-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var native=new TruckLib.ScsMap.Map();
            Road.Add(native,new(20,0,20),new(100,0,20),default);
            var neighboringRoad=Road.Add(native,new(4100,0,20),new(4200,0,20),default);
            var city=CityArea.Add(native,new(4150,0,25),"test",80,60);
            native.Save(Path.Combine(root,"map"),"europe");
            using var data=new GameDataManager(new FixtureMapFiles(root));
            data.Prepare(TestContext.Current.CancellationToken);

            SectorCoordinate[] current=[new(0,0)];
            var nearby=data.ReadWindow(current);
            var cache=new SpeedLimitAreaCache(data);
            var regions=cache.Update(nearby,current,[new(3999,0,20)],TestContext.Current.CancellationToken);

            var region=Assert.Single(regions);
            Assert.Equal(city.Uid.ToString("X16"),region.Id);
            Assert.Equal((SectorCoordinate?)new SectorCoordinate(1,0),region.OwnerSector);
            Assert.False(region.Urban);
            Assert.Null(data.Map.GetItem(neighboringRoad.Uid));
            Assert.Null(data.Map.GetNode(neighboringRoad.Node.Uid));
            Assert.Same(nearby,data.ReadWindow(current));

            var expanded=data.ReadWindow([new(1,0)]);
            Assert.Contains(neighboringRoad.Uid,expanded.MapItems.Keys);
            var publishedRegion=Assert.Single(data.TrafficDefinitions.ReadRegions(expanded));
            Assert.Equal(publishedRegion.Points,region.Points);
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void AResourceReadsEachSectorFileOnceAcrossOverlappingAndRevisitedWindows()
    {
        string root=Path.Combine(Path.GetTempPath(),"map-read-cache-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var native=new TruckLib.ScsMap.Map();Road.Add(native,new(10,0,10),new(100,0,10),default);Road.Add(native,new(4100,0,10),new(4200,0,10),default);
            native.Save(Path.Combine(root,"map"),"europe");
            var files=new FixtureMapFiles(root);using var data=new GameDataManager(files);
            data.ReadWindow([new(0,0)]);data.ReadWindow([new(0,0),new(1,0)]);data.ReadWindow([new(0,0)]);
            Assert.Contains(files.Reads.Keys,p=>p.EndsWith(".base"));Assert.All(files.Reads.Values,n=>Assert.Equal(1,n));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void SectorReadObserversStayWithTheirDatasetAndCanUnsubscribe()
    {
        string root = Path.Combine(Path.GetTempPath(), "sector-read-observers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var native = new TruckLib.ScsMap.Map();
            Road.Add(native, new(20, 0, 20), new(100, 0, 20), default);
            native.Save(Path.Combine(root, "map"), "europe");
            using var left = new GameDataManager(new FixtureMapFiles(root));
            using var right = new GameDataManager(new FixtureMapFiles(root));
            var records = new List<SectorReadObservation>();
            using (left.ObserveSectorReads(records.Add))
            {
                right.ReadWindow([new(0, 0)]);
                Assert.Empty(records);
                left.ReadWindow([new(0, 0)]);
                Assert.Single(records, item => item.Kind == SectorReadKind.Read);
            }
            int count = records.Count;
            left.ReadWindow([new(0, 0)]);
            Assert.Equal(count, records.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SectorEvidenceDistinguishesNativeAttemptsFromRequestsAndMemoryHits(bool corrupt)
    {
        string root = Path.Combine(Path.GetTempPath(), "sector-read-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var native = new TruckLib.ScsMap.Map();
            Road.Add(native, new(20, 0, 20), new(100, 0, 20), default);
            native.Save(Path.Combine(root, "map"), "europe");
            if (corrupt)
                File.WriteAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(root, "map", "europe"), "*.base")), []);

            using var data = new GameDataManager(new FixtureMapFiles(root));
            var records = new List<SectorReadObservation>();
            using var capture = data.ObserveSectorReads(records.Add);
            SectorCoordinate loaded = new(0, 0), empty = new(1, 0);
            SectorCoordinate[] requested = [loaded, empty];
            if (corrupt)
            {
                Assert.Throws<MapSectorReadException>(() => data.ReadWindow(requested));
            }
            else
            {
                data.ReadWindow(requested);
                data.ReadWindow(requested);
                Assert.Contains(records, item => item.Kind == SectorReadKind.Empty && item.Sector == empty);
                Assert.Equal(2, records.Count(item => item.Kind == SectorReadKind.MemoryHit));
            }
            var read = Assert.Single(records, item => item.Kind == SectorReadKind.Read);
            Assert.Equal(loaded, read.Sector);
            Assert.Equal(corrupt, read.Failure is not null);
            Assert.Contains(records, item => item.Kind == SectorReadKind.Requested && item.Sector == empty);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyPublishedSignDependenciesWakeTheOwnerProjection(bool signFirst)
    {
        string root = Path.Combine(Path.GetTempPath(), "sign-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var token = TestContext.Current.CancellationToken;
            var native = new TruckLib.ScsMap.Map();
            var currentRoad = Road.Add(native, new(3900, 0, 3993), new(3999, 0, 3993), default);
            var competitor = Road.Add(native, new(4001, 0, 3999), new(4070, 0, 3999), default);
            currentRoad.RoadType = competitor.RoadType = "test";
            var compound = Compound.Add(native, new(3997, 0, 4002));
            var sign = Sign.Add(compound, new(3997, 0, 4002), "test");
            sign.Node.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2);
            native.Save(Path.Combine(root, "map"), "europe");

            string definitions = Path.Combine(root, "def", "world");
            Directory.CreateDirectory(definitions);
            File.WriteAllText(Path.Combine(definitions, "road_look.sii"),
                "SiiNunit { road_look : road.test { lanes_left[]: traffic_lane.local lanes_right[]: traffic_lane.local } }");
            File.WriteAllText(Path.Combine(definitions, "traffic_rules.sii"),
                "SiiNunit { traffic_rule_data : traffic_rule.limit_60 { rule: speed_limit num_params[]: 60 } }");
            File.WriteAllText(Path.Combine(definitions, "sign.test.sii"),
                "SiiNunit { sign_model : sign.test { traffic_rule: traffic_rule.limit_60 } }");

            var files = new FixtureMapFiles(root);
            using var data = new GameDataManager(files);
            var coordinator = new MapRetryCoordinator();
            var waits = new SignProjectionWaits(coordinator);
            var associations = data.GetSignAssociations(token);
            Assert.Equal(currentRoad.Uid, Assert.Single(associations.Components(new(sign.Uid))));
            Assert.Null(data.Map.GetItem(sign.Uid));
            var active = data.ReadWindow([new(0, 0)]);
            var source = Assert.IsType<Road>(data.Map.GetItem(currentRoad.Uid));
            var edge = new LinkEts2Nav.Core.RouteEdge(source.Uid.ToString("X16"),
                source.Node.Uid, source.ForwardNode.Uid, TrafficRuleDefinitionReader.SampleRoadReference(source));

            NearbyMapSnapshot Publish(TruckLib.ScsMap.Map window, long revision)
            {
                var reads = files.Reads.ToArray();
                var published = data.Map.CaptureObjects();
                var projection = new AssociatedSignProjection.Window(data, window, published, token);
                var snapshot = new NearbyMapSnapshot(window, [], [], [])
                {
                    PublishedObjects = published,
                    PendingSignProjections = projection.Pending,
                    RoadTrafficRules = projection.Build([], [], token)
                };
                waits.BeforeAdopt(snapshot);
                coordinator.Adopt(snapshot, revision);
                var result = waits.AfterAdopt(snapshot);
                Assert.Equal(reads, files.Reads.ToArray());
                return result;
            }

            var initial = Publish(active, 1);
            var missing = initial.PendingSignProjections[currentRoad.Uid];
            Assert.Contains(new(MapObjectKind.PublishedItem, sign.Uid), missing.Keys);
            Assert.Single(missing.Keys);
            Assert.False(initial.RoadTrafficRules.SignProjections!.Contains(edge));
            string key = $"sign-projection:{currentRoad.Uid:X16}";
            using var original = coordinator.Query<RoadTrafficRuleData>(key,
                _ => throw new InvalidOperationException("Expected an existing sign wait."), token).Retry!;

            SectorCoordinate signSector = new(0, 1), roadSector = new(1, 0);
            data.ReadWindow([signFirst ? signSector : roadSector]);
            var partial = Publish(active, 2);
            Assert.Equal(!signFirst, partial.PendingSignProjections.ContainsKey(currentRoad.Uid));
            Assert.Equal(signFirst, partial.RoadTrafficRules.SignProjections!.Contains(edge));
            if (signFirst)
            {
                Assert.True(original.Capture().Result.IsSuccess);
                Assert.Same(partial.RoadTrafficRules, original.Capture().Result.Value);
            }
            else
            {
                Assert.True(original.Capture().Active);
                Assert.Equal(2, original.Capture().Revision);
            }

            data.ReadWindow([signFirst ? roadSector : signSector]);
            var ready = Publish(active, 3);
            Assert.Empty(ready.PendingSignProjections);
            if (!signFirst)
            {
                Assert.True(original.Capture().Result.IsSuccess);
                Assert.Same(ready.RoadTrafficRules, original.Capture().Result.Value);
            }
            Assert.True(ready.RoadTrafficRules.SignProjections!.Contains(edge));
            var raw = Assert.IsType<Sign>(data.Map.GetItem(sign.Uid));
            Assert.Equal(sign.Node.Position, raw.Node.Position);
            Assert.Null(initial.PublishedObjects!.Item(sign.Uid));
            Assert.Contains(ready.RoadTrafficRules.SignProjections.On(edge), projected => projected.SignId == sign.Uid.ToString("X16"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ACameraSourcePublishedFromAnotherSectorCompletesTheExistingOwnerWait()
    {
        string root = Path.Combine(Path.GetTempPath(), "camera-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var token = TestContext.Current.CancellationToken;
            var native = new TruckLib.ScsMap.Map();
            var road = Road.Add(native, new(3900, 0, 3995), new(3999, 0, 3995), default);
            road.RoadType = "test";
            var container = Compound.Add(native, new(3940, 0, 4001));
            var sign = Sign.Add(container, container.Node.Position, "camera");
            sign.Node.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
            native.Save(Path.Combine(root, "map"), "europe");
            Write("def/world/road_look.sii",
                "SiiNunit { road_look : road.test { lanes_left[]: traffic_lane.local lanes_right[]: traffic_lane.local lanes_right[]: traffic_lane.local } }");
            Write("def/world/sign.camera.sii",
                "SiiNunit { sign_model : sign.camera { model_desc: \"/model/camera.pmd\" } }");
            Write("unit/hookup/camera.sii",
                "SiiNunit { speed_camera : speedcam.test {\n measurement_distance: 0.0\n trigger_distance: 2.0\n } }");
            File.WriteAllBytes(Local("model/camera.pmd"), PmdVariantReaderTests.Pmd());
            File.WriteAllBytes(Local("model/camera.pmg"), Pmg());

            var files = new FixtureMapFiles(root);
            using var data = new GameDataManager(files);
            var associations = data.PrepareCameraAssociations(token);
            Assert.Contains(new CameraIdentity(sign.Uid, 0), associations.Cameras(road.Uid));
            var ownerWindow = data.ReadWindow([new(0, 0)]);
            var owner = Assert.IsType<Road>(data.Map.GetItem(road.Uid));
            var passage = data.GetRoadNavigation(owner)!.Edge(true);
            var retries = new MapRetryCoordinator();
            var waits = new CameraProjectionWaits(retries);

            NearbyMapSnapshot Publish(long revision)
            {
                long reads = data.Statistics.ResourceReads;
                var objects = data.Map.CaptureObjects();
                var projection = CameraProjectionIndex.Build(data, ownerWindow, objects, [], new Dictionary<ulong, MapObjectKey[]>(), token);
                var snapshot = new NearbyMapSnapshot(ownerWindow, [], [], [])
                    { CameraProjections = projection, PublishedObjects = objects };
                waits.BeforeAdopt(snapshot);
                retries.Adopt(snapshot, revision);
                waits.AfterAdopt(snapshot);
                Assert.Equal(reads, data.Statistics.ResourceReads);
                return snapshot;
            }

            var first = Publish(1);
            Assert.Contains(new MapObjectKey(MapObjectKind.PublishedItem, sign.Uid), first.CameraProjections!.Pending[road.Uid].Keys);
            Assert.Null(first.CameraProjections.For(passage));
            using var waiting = retries.Query<CameraProjectionIndex>($"camera-projection:{road.Uid:X16}",
                _ => throw new InvalidOperationException("Expected the existing camera wait."), token).Retry!;
            data.ReadWindow([new(0, 1)]);
            var second = Publish(2);
            Assert.Same(second.CameraProjections, waiting.Capture().Result.Value);
            Assert.Empty(second.CameraProjections!.Pending);
            var projected = Assert.Single(second.CameraProjections.For(passage)!.Events);
            Assert.Equal(new CameraIdentity(sign.Uid, 0).ToString(), projected.Camera.Id);
            Assert.NotEqual(projected.Entry.Position, projected.ActionPoint.Position);
            Assert.Same(data.GetRoadNavigation(owner)!.Forward.Points, passage.Points);
            Assert.Empty(second.CameraProjections.For(data.GetRoadNavigation(owner)!.Edge(false))!.Events);
            Assert.Null(first.PublishedObjects!.Item(sign.Uid));
        }
        finally { Directory.Delete(root, recursive: true); }

        string Local(string path)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            return file;
        }

        void Write(string path, string text) => File.WriteAllText(Local(path), text);

        static byte[] Pmg()
        {
            var hookup = Encoding.ASCII.GetBytes("speedcam.test\0");
            var bytes = new byte[180 + hookup.Length];
            new byte[] { 0x15, (byte)'g', (byte)'m', (byte)'P' }.CopyTo(bytes, 0);
            void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
            Put(8, 1); Put(20, 1); Put(76, 112); Put(80, 136); Put(88, 180); Put(92, hookup.Length);
            Put(128, 1); Put(156, BitConverter.SingleToInt32Bits(1)); Put(160, BitConverter.SingleToInt32Bits(1));
            hookup.CopyTo(bytes, 180);
            return bytes;
        }
    }

    [Fact]
    public void SectorFilesAndModelMeshesShareTheByteBudgetAndPreserveOpenStreamsAndDefinitions()
    {
        string root=Path.Combine(Path.GetTempPath(),"sector-byte-cache-"+Guid.NewGuid().ToString("N"));
        string Write(string path,params byte[] content)
        {
            var local=Path.Combine(root,path.TrimStart('/'));Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            File.WriteAllBytes(local,content);return path;
        }
        try
        {
            var a=Write("/map/custom/sec+0000+0000.base",1,2,3,4);
            var b=Write("/map/custom/sec+0001+0000.aux",5,6,7,8);
            var c=Write("/model/landmark.pmg",9,10,11,12);
            var oversized=Write("/model/distant.pmg",new byte[9]);
            var fixedData=Write("/def/shared.data",1,2,3);
            var files=new FixtureMapFiles(root);using var data=new GameDataManager(files);
            var store=new GameResourceStore(data,()=>files,"/map/custom.mbd",rawFileBudget:8);
            const string missing="/map/custom/sec+0004+0000.snd";
            var failure=Assert.Throws<FileNotFoundException>(()=>store.Open(missing));
            Parallel.For(0,16,_=>{using var reader=store.Open(a);Assert.Equal(1,reader.ReadByte());});
            Assert.Equal(1,files.Reads[a]);
            using var first=store.Open(a);
            store.Read(fixedData);store.Read(b);store.Read(a);store.Read(c);

            store.Read(oversized);store.Read(oversized);
            Assert.Equal(2,files.Reads[oversized]);
            store.Read(a);store.Read(c);
            Assert.Equal(1,files.Reads[a]);Assert.Equal(1,files.Reads[c]);
            store.Read(b);Assert.Equal(2,files.Reads[b]);
            store.Read(a);Assert.Equal(2,files.Reads[a]);
            var held=new byte[4];first.ReadExactly(held);Assert.Equal(new byte[]{1,2,3,4},held);
            store.Read(fixedData);Assert.Equal(1,files.Reads[fixedData]);
            Assert.Same(failure,Assert.Throws<FileNotFoundException>(()=>store.Open(missing)));
            Assert.Equal(1,files.Reads[missing]);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void RevisitingAnEvictedNativeSectorReconstructsTheSameMapObjects()
    {
        string root=Path.Combine(Path.GetTempPath(),"map-window-eviction-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var native=new TruckLib.ScsMap.Map();var road=Road.Add(native,new(10,0,10),new(100,0,10),default);
            Road.Add(native,new(4100,0,10),new(4200,0,10),default);native.Save(Path.Combine(root,"map"),"mod");
            var files=new FixtureMapFiles(root);using var data=new GameDataManager(files);
            var parts=Directory.GetFiles(Path.Combine(root,"map","mod"),"sec+0000+0000.*");
            int oneSector=checked((int)parts.Sum(p=>new FileInfo(p).Length));
            var store=new GameResourceStore(data,()=>files,"/map/mod.mbd",oneSector);
            var first=TruckLib.ScsMap.Map.Open("/map/mod.mbd",store,[new(0,0)]);
            _=TruckLib.ScsMap.Map.Open("/map/mod.mbd",store,[new(1,0)]);
            var revisited=TruckLib.ScsMap.Map.Open("/map/mod.mbd",store,[new(0,0)]);
            Assert.True(first.MapItems.ContainsKey(road.Uid));Assert.True(revisited.MapItems.ContainsKey(road.Uid));
            Assert.Equal(2,files.Reads["/map/mod/sec+0000+0000.base"]);Assert.Equal(1,files.Reads["/map/mod.mbd"]);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void AReadWindowPreservesNavigationItemsAndBorrowedTerrain()
    {
        string root=Path.Combine(Path.GetTempPath(),"map-window-items-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var native=new TruckLib.ScsMap.Map();
            var borrowed=Road.Add(native,new(10,0,10),new(100,0,10),default,16,10);
            var road=Road.Add(native,new(10,0,30),new(100,0,30),default,16,10);
            var descriptor=new TruckLib.Models.Ppd.PrefabDescriptor
            {
                Nodes=[new(){Position=Vector3.Zero,Direction=-Vector3.UnitZ}]
            };
            var prefab=Prefab.Add(native,new(200,0,60),"prefab",descriptor);
            var decoration=Model.Add(native,new(200,0,10),"decor",default,default);decoration.ModelHookups=false;
            for(int i=0;i<64;i++)Model.Add(native,new(400+i,0,10),"decor",default,default).ModelHookups=false;
            var camera=Model.Add(native,new(200,0,20),"camera",default,default);camera.ModelHookups=true;
            var sign=Sign.Add(native,new(200,0,30),"sign");
            var compound=Compound.Add(native,new(200,0,40));
            var nested=Sign.Add(compound,new(199,0,40),"nested");
            native.Save(Path.Combine(root,"map"),"europe");
            var host=new TruckLib.ScsMap.Map();host.MapItems.Add(borrowed.Uid,borrowed);
            host.Nodes.Add(borrowed.Node.Uid,borrowed.Node);host.Nodes.Add(borrowed.ForwardNode.Uid,borrowed.ForwardNode);
            using var data=new GameDataManager(new FixtureMapFiles(root),map:host);
            var window=data.ReadWindow([new(0,0)]);
            Assert.True(window.MapItems.EnsureCapacity(0)<64);
            var local=Assert.IsType<Road>(window.MapItems[road.Uid]);
            Assert.Null(local.Left.Terrain);Assert.Null(local.Right.Terrain);
            Assert.Same(window.Nodes[road.Node.Uid],local.Node);
            var junction=Assert.IsType<Prefab>(window.MapItems[prefab.Uid]);
            Assert.All(junction.PrefabNodes,n=>Assert.Null(n.Terrain));
            Assert.Same(window.Nodes[prefab.Nodes[0].Uid],junction.Nodes[0]);
            Assert.Same(borrowed,window.MapItems[borrowed.Uid]);Assert.NotNull(borrowed.Left.Terrain);
            Assert.False(window.MapItems.ContainsKey(decoration.Uid));Assert.True(window.Nodes.ContainsKey(decoration.Node.Uid));
            Assert.True(Assert.IsType<Model>(window.MapItems[camera.Uid]).ModelHookups);
            Assert.Same(window.MapItems[sign.Uid],data.Map.GetItem<Sign>(sign.Uid));
            var nestedInWindow = Assert.Single(LoadedMapItems.Enumerate(window.MapItems.Values).OfType<Sign>(), i => i.Uid == nested.Uid);
            Assert.Same(nestedInWindow,data.Map.GetItem<Sign>(nested.Uid));
            Assert.Same(nestedInWindow,data.Map.CaptureObjects().Item(nested.Uid));
        }
        finally{Directory.Delete(root,true);}
    }
}
