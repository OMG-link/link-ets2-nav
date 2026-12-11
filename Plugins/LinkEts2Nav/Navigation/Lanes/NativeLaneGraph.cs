namespace LinkEts2Nav.Core;

/// <summary>Indexes the loaded directed native graph. No route, vehicle, or virtual lane-change edges.</summary>
public sealed class NativeLaneGraph
{
    public IReadOnlyList<RouteEdge> Edges {get;}
    private readonly Lazy<NativeLaneGraph> throughTraffic;
    /// <summary>Ordinary continuation and merging queries exclude optional same-interface returns.</summary>
    public NativeLaneGraph ThroughTraffic=>throughTraffic.Value;
    private readonly Dictionary<ulong,IReadOnlyList<RouteEdge>> starts;
    private readonly Dictionary<string,IReadOnlyList<RouteEdge>> prefabs;
    private readonly Dictionary<ulong, NativeLaneGeometry> prefabGeometry;
    internal LaneTraceStructures TraceStructures { get; }
    public NativeLaneGraph(IReadOnlyList<RouteEdge> edges) : this(edges, []) { }

    internal NativeLaneGraph(IReadOnlyList<RouteEdge> edges, IEnumerable<NativeLaneGeometry> geometry,
        LaneTraceStructures? traceStructures=null)
    {
        Edges=Array.AsReadOnly(edges.ToArray());
        prefabGeometry = geometry.ToDictionary(prefab => prefab.PrefabUid);
        TraceStructures=traceStructures??LaneTraceStructures.Empty;
        throughTraffic=new(()=>Edges.Any(e=>e.ReturnsToEntry)
            ? new NativeLaneGraph(Edges.Where(e=>!e.ReturnsToEntry).ToArray(), prefabGeometry.Values, TraceStructures) : this);
        starts=edges.GroupBy(e=>e.StartNodeUid).ToDictionary(g=>g.Key,g=>(IReadOnlyList<RouteEdge>)Array.AsReadOnly(g.ToArray()));
        prefabs=edges.Where(e=>Prefab(e) is not null).GroupBy(e=>Prefab(e)!)
            .ToDictionary(g=>g.Key,g=>(IReadOnlyList<RouteEdge>)Array.AsReadOnly(g.ToArray()),StringComparer.Ordinal);
    }
    public IReadOnlyList<RouteEdge> From(ulong node)=>starts.GetValueOrDefault(node)??[];
    public IReadOnlyList<RouteEdge> InPrefab(RouteEdge edge)
        =>Prefab(edge) is {} id?prefabs.GetValueOrDefault(id)??[]:[];
    internal NativeLaneGeometry? PrefabGeometry(ulong prefabUid) => prefabGeometry.GetValueOrDefault(prefabUid);
    public static string? Prefab(RouteEdge edge)=>edge.Id.StartsWith("prefab:",StringComparison.Ordinal)?edge.Id.Split(':')[1]:null;
    internal static ulong? ComponentUid(RouteEdge edge)
        => ulong.TryParse(Prefab(edge)??edge.Id,System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture,out ulong uid)?uid:null;
}
