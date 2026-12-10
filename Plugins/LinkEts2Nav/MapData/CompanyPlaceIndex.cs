using System.Globalization;
using TruckLib;
using TruckLib.ScsMap;
using TruckLib.Sii;
namespace LinkEts2Nav.Map;

public sealed record CompanyPlace(ulong Uid,ulong PrefabUid,string CompanyToken,string CityToken,string? DisplayName);
/// <summary>Explicit company ownership only: no nearest-place or task-target guessing.</summary>
public sealed class CompanyPlaceIndex
{
    public static CompanyPlaceIndex Empty {get;}=new([],[]);
    public IReadOnlyList<CompanyPlace> Places {get;}
    private readonly Dictionary<ulong,ulong[]> prefabsByTerminal;
    public CompanyPlaceIndex(IReadOnlyList<CompanyPlace> places,IEnumerable<Prefab> prefabs)
    {
        Places=places;
        prefabsByTerminal=prefabs.SelectMany(p=>p.Nodes.Select(n=>(n.Uid,p.Uid)))
            .GroupBy(p=>p.Item1).ToDictionary(g=>g.Key,g=>g.Select(p=>p.Item2).Distinct().ToArray());
    }
    internal static MissingMapObjects? PendingOwnership(TruckLib.ScsMap.Map map,ulong nodeUid)
    {
        if(!map.Nodes.TryGetValue(nodeUid,out var raw)||raw is not Node node)return null;
        var keys=new[]{node.BackwardItem,node.ForwardItem}.OfType<IMapObject>()
            .Select(owner=>map.MapItems.GetValueOrDefault(owner.Uid)).OfType<Prefab>()
            .SelectMany(prefab=>prefab.SlaveItems).OfType<IMapObject>()
            .Where(item=>item is not MapItem&&!map.MapItems.ContainsKey(item.Uid))
            .Select(item=>new MapObjectKey(MapObjectKind.Item,item.Uid)).Distinct().ToArray();
        return keys.Length==0?null:new(keys,$"Terminal {nodeUid:X16} needs the prefab's ownership references.")
            {QueryAnchor=node.Position};
    }

    public CompanyPlace? AtTerminal(ulong nodeUid)
    {
        if(!prefabsByTerminal.TryGetValue(nodeUid,out var prefabs))return null;
        var candidates=Places.Where(c=>prefabs.Contains(c.PrefabUid)).ToArray();
        return candidates.Length==1&&candidates[0].DisplayName is not null?candidates[0]:null;
    }
}

/// <summary>Company names share the dataset catalogue; placed companies retain explicit prefab ownership.</summary>
public sealed class CompanyPlaceReader(GameDataManager data)
{
    public CompanyPlaceReader(IFileSystem fs):this(GameDataManager.From(fs)) { }
    private Dictionary<string,string?>? names;
    public List<string> Diagnostics {get;}=[];
    public IReadOnlyDictionary<string,string?> ReadNames()=>names??=ReadDefinitions();
    public CompanyPlaceIndex Build(TruckLib.ScsMap.Map map)
    {
        var companies=LoadedMapItems.Enumerate(map.MapItems.Values).OfType<Company>().ToArray();
        if(companies.Length==0)return CompanyPlaceIndex.Empty;
        names??=ReadDefinitions();
        return new(companies.Where(c=>c.Prefab is not null).Select(c=>new CompanyPlace(c.Uid,c.Prefab.Uid,
            c.CompanyName.ToString(),c.CityName.ToString(),names.GetValueOrDefault(c.CompanyName.ToString()))).ToArray(),map.MapItems.Values.OfType<Prefab>());
    }
    private Dictionary<string,string?> ReadDefinitions()
    {
        var result=new Dictionary<string,string?>(StringComparer.Ordinal);
        foreach(var path in data.GetFiles("/def/").Where(p=>data.GetParent(p).TrimEnd('/')=="/def"&&Path.GetFileName(p).StartsWith("company",StringComparison.Ordinal)&&p.EndsWith(".sii",StringComparison.Ordinal)).Order())
        {
            foreach(var unit in data.GetSii(path).OfClass("company_permanent"))
            {
                if(!unit.Attributes.TryGetValue("name",out var v)||v is null)continue;
                object value=v;string name=(Convert.ToString(value.GetType().GetProperty("Value")?.GetValue(value)??value,CultureInfo.InvariantCulture)??"").Trim('"').Trim().Normalize();
                result[unit.Name.Split('.').Last()]=name.Length is >0 and <=128&&!name.Contains("@@",StringComparison.Ordinal)&&!name.Any(char.IsControl)?name:null;
                if(result[unit.Name.Split('.').Last()] is null)Diagnostics.Add("Company yard display name unresolved: "+unit.Name+", definition="+path+", source value="+name);
            }
        }
        return result;
    }
}
