using LinkEts2Nav.Runtime;
using LinkEts2Nav.Core;
using System.Numerics;
using TruckLib;
using TruckLib.ScsMap;
using TruckLib.Sii;
namespace LinkEts2Nav.Map;

/// <summary>Host-owned port/interface membership plus explicitly defined transport links.</summary>
public sealed class FerryJourneyIndex
{
    private readonly Dictionary<ulong,HashSet<string>> portsByUid=[];
    private readonly Dictionary<ulong,Vector3> portPositions=[];
    private readonly HashSet<(string From,string To)> connections=[];
    private readonly HashSet<(string From,string To)> landConnections=[];
    private readonly Dictionary<ulong,FerryPort> activationPorts=[];
    private readonly Dictionary<ulong,FerryPort> stationActivations=[];
    private readonly FerryPort[] departureStations;
    private readonly FerryPort[] arrivalStations;
    public IReadOnlyList<FerryPort> Ports { get; }
    internal IReadOnlyList<(FerryPort Source, FerryPort Target)> DirectedLinks { get; }
    internal IReadOnlyList<(FerryPort Source,FerryPort Target)> LandLinks { get; }
    internal IReadOnlyList<string> ConnectionIssues { get; }
    public FerryJourneyIndex(TruckLib.ScsMap.Map host,IEnumerable<(string From,string To)> links,IReadOnlyDictionary<string,string>? names=null)
        :this(new GameMapData(host),links,names) { }
    public FerryJourneyIndex(GameMapData map,IEnumerable<(string From,string To)> links,IReadOnlyDictionary<string,string>? names=null)
        :this(map,links,names,null) { }
    internal FerryJourneyIndex(GameMapData map,IEnumerable<(string From,string To)> links,IReadOnlyDictionary<string,string>? names,
        Func<Prefab,IReadOnlyList<FreeNavigationArea>>? areas)
    {
        var issues = new List<string>();
        foreach (var (from, to) in links)
        {
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || from == to)
                issues.Add($"{from} -> {to}: the definition must identify two different stations");
            else connections.Add((from, to));
        }
        var linkedStations=connections.SelectMany(link=>new[]{link.From,link.To}).ToHashSet(StringComparer.Ordinal);
        var ferries=new Dictionary<ulong,Ferry>();
        var prefabsByFerry=new Dictionary<ulong,List<Prefab>>();
        foreach(var ferry in map.GetItems<Ferry>())ferries.Add(ferry.Uid,ferry);
        foreach(var prefab in map.GetItems<Prefab>())
            if(prefab.Ferry is {} port)
            {
                if(!prefabsByFerry.TryGetValue(port.Uid,out var prefabs))prefabsByFerry[port.Uid]=prefabs=[];
                prefabs.Add(prefab);
            }
        var records=new List<FerryPort>();
        foreach(var ferry in ferries.Values)
        {
            if(ferry.Node is null)continue;
            var owners = (prefabsByFerry.GetValueOrDefault(ferry.Uid) ?? [])
                .Append(ferry.Prefab is not null ? map.GetItem<Prefab>(ferry.Prefab.Uid) : null)
                .OfType<Prefab>().DistinctBy(prefab => prefab.Uid).ToArray();
            var prefab = owners.Length == 1 ? owners[0] : null;
            string id=ferry.Port.ToString();
            records.Add(new(id,names?.GetValueOrDefault(id)??id,ferry.Uid,ferry.Node.Uid,ferry.Node.Position,
                prefab?.Uid??0,prefab?.Nodes.Select(n=>n.Uid).ToArray()??[],ferry.TrainTransport)
                {UnloadPosition=ferry.Node.Position+ferry.UnloadOffset,
                    Areas=prefab is not null&&linkedStations.Contains(id)?areas?.Invoke(prefab)??[]:[]});
        }
        Ports=records.AsReadOnly();
        var unique = records.GroupBy(port => port.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        void IndexActivations(IEnumerable<FerryPort> candidates,Dictionary<ulong,FerryPort> lookup)
        {
            foreach(var group in candidates
                .SelectMany(port=>new[]{port.NodeUid,port.ItemUid}.Distinct().Select(uid=>(Uid:uid,Port:port)))
                .GroupBy(alias=>alias.Uid).Where(group=>group.Key!=0&&group.Count()==1))
                lookup[group.Key]=group.Single().Port;
        }
        IndexActivations(unique.Values,stationActivations);
        IndexActivations(unique.Values.Where(port=>port.PrefabUid!=0),activationPorts);
        var directed = new List<(FerryPort,FerryPort)>();
        var land = new List<(FerryPort,FerryPort)>();
        foreach(var (from,to) in connections.OrderBy(link=>link.From,StringComparer.Ordinal).ThenBy(link=>link.To,StringComparer.Ordinal).ToArray())
        {
            if(!unique.TryGetValue(from,out var source)||!unique.TryGetValue(to,out var target)||source.Train!=target.Train)
            {
                connections.Remove((from,to));
                string reason=source is null||!unique.ContainsKey(to)?"station is missing or its ID is ambiguous":"station types differ";
                issues.Add($"{from} -> {to}: {reason}");
                continue;
            }
            directed.Add((source,target));

            if(activationPorts.GetValueOrDefault(source.NodeUid)!=source||activationPorts.GetValueOrDefault(target.NodeUid)!=target)
            {
                issues.Add($"{from} -> {to}: land route requires unique station prefab and activation node ownership");
                continue;
            }
            landConnections.Add((from,to));
            land.Add((source,target));
        }
        DirectedLinks=directed.AsReadOnly();
        LandLinks=land.AsReadOnly();
        departureStations=directed.Select(link=>link.Item1).Distinct().ToArray();
        arrivalStations=directed.Select(link=>link.Item2).Distinct().ToArray();
        ConnectionIssues = issues;
        void Add(ulong uid,string port,Vector3? position=null)
        {
            if(uid==0||string.IsNullOrEmpty(port))return;
            if(!portsByUid.TryGetValue(uid,out var names))portsByUid[uid]=names=new(StringComparer.Ordinal);
            names.Add(port);
            if(position is {} point)portPositions.TryAdd(uid,point);
        }
        foreach(var ferry in ferries.Values)
        {
            Add(ferry.Uid,ferry.Port.ToString(),ferry.Node?.Position);
            if(ferry.Node is not null)Add(ferry.Node.Uid,ferry.Port.ToString(),ferry.Node.Position);
            if(ferry.Prefab is not null&&map.GetItem<Prefab>(ferry.Prefab.Uid) is Prefab prefab)
                foreach(var node in prefab.Nodes)Add(node.Uid,ferry.Port.ToString(),node.Position);
        }
        // Prefab links can remain unresolved objects; use their UID without
        // relying on the optional reverse Ferry.Prefab reference being populated.
        foreach(var (ferryUid,prefabs) in prefabsByFerry)
            if(ferries.TryGetValue(ferryUid,out var ferry))
                foreach(var prefab in prefabs)
                    foreach(var node in prefab.Nodes)Add(node.Uid,ferry.Port.ToString(),node.Position);
    }
    internal (FerryPort Source,FerryPort Target)? MatchTransfer(Vector3 before,Vector3 after)
    {
        if(before==after)return null;
        var from=StationAt(before,arriving:false);
        if(from is null||from.AtDeparture(after)||from.AtArrival(after))return null;
        var to=StationAt(after,arriving:true);
        return to is not null&&to!=from&&!to.AtArrival(before)&&!to.AtDeparture(before)&&connections.Contains((from.Id,to.Id))
            ?(from,to):null;
    }

    internal FerryPort? StationAt(Vector3 position,bool arriving)
    {
        FerryPort? match=null;
        foreach(var station in arriving?arrivalStations:departureStations)
        {
            if(!(arriving?station.AtArrival(position):station.AtDeparture(position)))continue;
            if(match is not null)
                throw new NavigationContractException($"Transport {(arriving?"arrival":"departure")} at {position} matches stations {match.Id} and {station.Id}.");
            match=station;
        }
        return match;
    }

    public bool Connects(ulong from,ulong to)
        =>from!=to&&portsByUid.TryGetValue(from,out var a)&&portsByUid.TryGetValue(to,out var b)
            &&a.Count==1&&b.Count==1&&landConnections.Contains((a.Single(),b.Single()));

    /// <summary>A known port interface and activation/item UID share a physical port, not a sea leg.</summary>
    public bool TryPortPassage(ulong from,ulong to,out double chordMeters)
    {
        chordMeters=0;
        var port=activationPorts.GetValueOrDefault(from)??activationPorts.GetValueOrDefault(to);
        if(port is null)return false;
        if(from==to||!portsByUid.TryGetValue(from,out var a)||!portsByUid.TryGetValue(to,out var b)
            ||a.Count!=1||b.Count!=1||a.Single()!=port.Id||b.Single()!=port.Id
            ||!portPositions.TryGetValue(from,out var start)||!portPositions.TryGetValue(to,out var end))return false;
        chordMeters=Vector3.Distance(start,end);
        return double.IsFinite(chordMeters);
    }

    public IReadOnlyList<FerryRouteLeg> OnRoute(RouteSnapshot route)
    {
        var nodes=RouteStructureIdentity.Nodes(route);var legs=new List<FerryRouteLeg>();
        ulong? goal=route.ConfirmedGoalUid;
        for(int i=1;i<nodes.Length;i++)
        {
            if(!stationActivations.TryGetValue(nodes[i-1],out var from)||!stationActivations.TryGetValue(nodes[i],out var to)
                ||!connections.Contains((from.Id,to.Id)))continue;
            bool Owns(ulong uid,FerryPort port)=>portsByUid.TryGetValue(uid,out var stations)&&stations.Count==1&&stations.Contains(port.Id)
                &&!stationActivations.ContainsKey(uid);
            int entry=i-2,exit=i+1;
            while(entry>=0&&stationActivations.GetValueOrDefault(nodes[entry])==from)entry--;
            while(exit<nodes.Length&&stationActivations.GetValueOrDefault(nodes[exit])==to)exit++;
            if(entry>=0&&Owns(nodes[entry],from)&&exit<nodes.Length&&Owns(nodes[exit],to))
                legs.Add(new(from,to,nodes[entry],nodes[exit],goal){EntranceIndex=entry,ExitIndex=exit});
        }
        return legs;
    }

    public static FerryJourneyIndex Load(TruckLib.ScsMap.Map host,IFileSystem original,
        IReadOnlyList<string>? mods=null,CancellationToken token=default)
    {
        return Read(GameDataManager.From(original,mods),new GameMapData(host),token);
    }
    public static FerryJourneyIndex Load(GameDataManager data,CancellationToken token=default)
        =>Read(data,data.Map,token);
    internal static FerryJourneyIndex Read(GameDataManager fs,GameMapData map,CancellationToken token)
    {
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var path in fs.GetFiles("/def/").Where(p=>fs.GetParent(p).TrimEnd('/')=="/def"
            &&Path.GetFileName(p).StartsWith("ferry",StringComparison.Ordinal)&&p.EndsWith(".sii",StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            foreach(var unit in fs.GetSii(path).OfClass("ferry_data"))
                if(unit.Attributes.TryGetValue("ferry_name",out var value))names[unit.Name.Split('.').Last()]=((object)value).ToString()!.Trim('"');
        IReadOnlyList<FreeNavigationArea> Areas(Prefab prefab)
        {
            token.ThrowIfCancellationRequested();
            var resource=fs.World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor;
            return fs.GetPrefabNavigationDescription(prefab,resource) is {} descriptor
                ?FreeNavigationArea.Build(prefab,descriptor):[];
        }
        return new(map,ReadOfficialConnections(fs,token),names,Areas);
    }
    internal static IReadOnlyList<(string From,string To)> ReadOfficialConnections(GameDataManager fs,CancellationToken token)
    {
        var links=new List<(string From,string To)>();
        const string directory="/def/ferry/connection/";
        foreach(var path in fs.GetFiles(directory).Where(p=>p.EndsWith(".sii",StringComparison.Ordinal)
            &&fs.GetParent(p).TrimEnd('/')==directory.TrimEnd('/')).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            foreach(var unit in fs.GetSii(path).OfClass("ferry_connection"))
            {
                var name=unit.Name.Split('.');
                if(name.Length==3&&name[0]=="conn")links.Add((name[1],name[2]));
            }
        }
        return links;
    }

}
