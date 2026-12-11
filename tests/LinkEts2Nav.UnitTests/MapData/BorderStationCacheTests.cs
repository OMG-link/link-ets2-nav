using TruckLib.HashFs;
using TruckLib.ScsMap;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.UnitTests;

[Trait("Group","MapData")]
public sealed class BorderStationCacheTests
{
    [Fact]
    public void AssociationCachesShareOneReadAndRebuildOnlyTheMissingVersion()
    {
        using var directory=new TemporaryDirectory(Directory.CreateTempSubdirectory("border-associations-").FullName);
        string root=directory.Path;
        string archive=Path.Combine(root,"base.scs"), cache=Path.Combine(root,"cache");
        var map=new TruckLib.ScsMap.Map();
        Road.Add(map,new(10,0,10),new(80,0,10),default).RoadType="test";
        map.Save(Path.Combine(root,"map"),"europe");
        var writer=new HashFsV1Writer();
        using var hookups=new MemoryStream("SiiNunit { }"u8.ToArray());
        using var world=new MemoryStream("SiiNunit { road_look : road.test { lanes_right[]: traffic_lane.local } }"u8.ToArray());
        using var signs=new MemoryStream("SiiNunit { }"u8.ToArray());
        writer.Add(hookups,"/unit/hookup/test.sii");
        writer.Add(world,"/def/world/road_look.sii");
        writer.Add(signs,"/def/sign/test.sii");
        var streams=Directory.GetFiles(Path.Combine(root,"map"),"*",SearchOption.AllDirectories)
            .Select(file=>(File:file,Stream:File.OpenRead(file))).ToArray();
        try
        {
            foreach(var (file,stream) in streams)
                writer.Add(stream,"/"+Path.GetRelativePath(root,file).Replace(Path.DirectorySeparatorChar,'/'));
            writer.Save(archive);
        }
        finally{foreach(var (_,stream) in streams)stream.Dispose();}

        string[] Build()
        {
            using var mount=new OfficialArchiveMount([archive]);
            using var data=GameDataManager.FromMountedArchives(mount,cache);
            var messages=new List<string>();
            data.PrepareAssociationIndexes(TestContext.Current.CancellationToken,messages.Add);
            Assert.Empty(data.BorderStations);
            return messages.ToArray();
        }
        static void Reads(string[] messages,int count) => Assert.Equal(count,messages.Count(line=>line.StartsWith("Association map read:")));
        Reads(Build(),1);
        var hit=Build();
        Reads(hit,0);
        Assert.Equal(3,hit.Count(line=>line.Contains("association cache hit:")));
        string border=Assert.Single(Directory.GetFiles(cache,"*.border.*"));
        File.Delete(border);
        var rebuilt=Build();
        Reads(rebuilt,1);
        Assert.Contains(rebuilt,line=>line.StartsWith("Border association cache write"));
        Assert.Equal(2,rebuilt.Count(line=>line.Contains("association cache hit:")));

        using var identityMount=new OfficialArchiveMount([archive]);
        using var identityData=GameDataManager.FromMountedArchives(identityMount,cache);
        var token=TestContext.Current.CancellationToken;
        byte[] Key()=>identityData.GetAssociationIdentity(token)!;
        int futureVersion=BorderStationCache.BuildVersion+1;
        Assert.Null(BorderStationCache.TryOpen(cache,Key,token,null,futureVersion));
        var updated=BorderStationCache.Build(cache,Key,token,null,()=>new HashSet<ulong>{42},futureVersion);
        Assert.Equal(new ulong[]{42},updated);
        Assert.Empty(BorderStationCache.TryOpen(cache,Key,token,null)!);
        Assert.Equal(new ulong[]{42},BorderStationCache.TryOpen(cache,Key,token,null,futureVersion)!);
    }

    private sealed class TemporaryDirectory(string path):IDisposable
    {
        public string Path=>path;
        public void Dispose()=>Directory.Delete(path,recursive:true);
    }
}
