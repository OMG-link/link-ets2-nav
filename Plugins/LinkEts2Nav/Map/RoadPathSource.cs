using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
using GameMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

/// <summary>A concrete SDK entry in a complete known geometry component.</summary>
public sealed record RouteComponentEntry(RouteComponent Route,int VisitIndex,double AlongMeters);

/// <summary>Builds provable directed road paths; unknown prefab geometry is never invented.</summary>
public sealed class RoadPathSource:IDisposable
{
    private sealed record RouteChunks(GameMap Window,IReadOnlyList<RouteComponent> Chunks,
        IReadOnlyList<MapQueryIssue> Issues,IReadOnlyList<string> Diagnostics);
    private RouteChunks CaptureRouteChunks(IReadOnlyList<string> diagnostics)=>new(sourceMap,cachedChunks,mapIssues.ToArray(),diagnostics);
    private readonly IMapRetryScheduler? retries;
    private readonly FerryJourneyIndex? ferries;
    private MapRetryHandle<RouteChunks>? routeRetry;
    private HashSet<MapObjectKey>? routeKeys;
    private Func<MapRetryContext,MapQueryResult<RouteChunks>>? routeQuery;
    private string? routeOperationKey;
    private long routeWaitScope=-1;
    private readonly Dictionary<(ulong, ulong), Road> links = new();
    private readonly Dictionary<ulong, RouteEdge> samples = new();
    private readonly Dictionary<ulong, List<Road>> incidentRoads = new();
    private readonly HashSet<(ulong, ulong)> ambiguous = new();
    private readonly Road[] roads;
    private readonly Func<Road,bool,bool?>? playerAccess;
    private readonly Func<Road,double?>? roadHalfWidth;
    internal Func<Road,bool,IReadOnlyList<bool?>?>? RoadLaneAccess { private get; init; }
    private AnchoredRoadLanes? anchoredLanes;
    private readonly Dictionary<(ulong, ulong), RouteEdge> junctionLinks = new();
    private readonly HashSet<ulong> boundaryNodes = new();
    private readonly DirectedPathMatcher matcher = new();
    private readonly IReadOnlyList<RouteEdge> prefabGeometry;
    private PrefabLanePositionIndex? prefabPositions;
    private readonly Action<string>? diagnosticLog;
    private readonly Func<ulong,MapQueryIssue>? missingConnection;
    private readonly Action<MapQueryIssue>? reportMapIssue;
    private readonly Action<Node,Node>? validateMissingPrefabPassage;
    private readonly GameMap sourceMap;
    private readonly List<MapQueryIssue> mapIssues=[];
    public IReadOnlyList<MapQueryIssue> MapIssues=>mapIssues;
    public MapQueryIssue DescribeMissingConnection(ulong node)=>missingConnection?.Invoke(node)
        ??GameDataManager.DescribeMissingNativeObjects(sourceMap,node);
    public void ReportMapIssue(MapQueryIssue issue)
    {
        bool Same(MapQueryIssue existing)=>existing.Reason==issue.Reason&&existing.QueryAnchor==issue.QueryAnchor&&(existing,issue) switch
        {
            (MissingMapObjects a,MissingMapObjects b)=>a.Keys.SequenceEqual(b.Keys),
            (MapQueryFailure a,MapQueryFailure b)=>a.Kind==b.Kind,
            _=>false
        };
        if(!mapIssues.Any(Same))
        {
            mapIssues.Add(issue);reportMapIssue?.Invoke(issue);
            if(issue is MissingMapObjects missing&&retries is not null&&routeQuery is not null)
            {
                routeKeys!.UnionWith(missing.Keys);
                var lease=retries.WaitFor(routeOperationKey!,missing,CaptureRouteChunks([]),routeQuery);
                routeRetry?.Dispose();routeRetry=lease;
            }
        }
    }
    private readonly HashSet<(ulong,ulong)> reportedAmbiguities = new();
    private readonly HashSet<(ulong,ulong)> reportedLoadedConnectionFailures = new();
    private ulong[]? cachedNodes;
    private (bool Truncated,ulong? Terminal) cachedRouteMeaning;
    private readonly Dictionary<RouteComponent,ObservedRouteLanes> observedLanes=new(ReferenceEqualityComparer.Instance);
    private readonly IReadOnlyDictionary<ulong,RoundaboutStructure>? rings;
    public int RouteStructureBuildCount { get; private set; }
    private IReadOnlyList<RouteComponent> cachedChunks = [];
    private IReadOnlyList<RouteEdge>? navigationGraph;
    private readonly IReadOnlyDictionary<NativeRoadKey,RouteEdge>? preparedEdges;

    internal RoadPathSource(NearbyMapSnapshot window,Action<string>? log=null,bool retry=true)
        :this(window.Map,window.PrefabPaths,log,window.NativeGraph,
            playerAccess:window.Data is {} data?data.SpeedLimits.RoadPlayerAccess:null,
            missingConnection:window.MissingConnection,retries:retry?window.Retries:null,ferries:window.Ferries)
    {
        rings=window.RoadStructures;
        if(window.Data is {} dataset)
        {
            RoadLaneAccess = dataset.SpeedLimits.RoadLanePlayerAccess;
            RoadNavigation = dataset.RoadNavigationForWindow;
            validateMissingPrefabPassage=(entry,exit)=>dataset.ValidateMissingPrefabPassage(window.Map,window.Companies,entry,exit);
        }
    }

    public RoadPathSource(GameMap map, IReadOnlyList<RouteEdge>? junctions = null,Action<string>? log=null,NativeLaneGraph? native=null,Func<Road,bool,bool?>? playerAccess=null,Func<Road,double?>? roadHalfWidth=null,
        Func<ulong,MapQueryIssue>? missingConnection=null,Action<MapQueryIssue>? reportMapIssue=null,IMapRetryScheduler? retries=null,FerryJourneyIndex? ferries=null)
    {
        this.retries=retries;this.ferries=ferries;
        diagnosticLog=log;
        sourceMap=map;
        this.missingConnection=missingConnection;this.reportMapIssue=reportMapIssue;
        this.playerAccess=playerAccess;this.roadHalfWidth=roadHalfWidth;
        navigationGraph=native?.Edges;
        preparedEdges=native?.Edges.ToDictionary(NativeRoadKey.Of);
        roads = map.MapItems.Values.OfType<Road>().Where(r=>CanUse(r,true)||CanUse(r,false)).ToArray();
        foreach (var road in roads)
        {
            if (road.Node is null || road.ForwardNode is null) continue;
            AddIncidentRoad(road.Node.Uid, road);
            AddIncidentRoad(road.ForwardNode.Uid, road);
            if(CanUse(road,true))AddLink((road.Node.Uid, road.ForwardNode.Uid), road);
            if(CanUse(road,false))AddLink((road.ForwardNode.Uid, road.Node.Uid), road);
            boundaryNodes.Add(road.Node.Uid);
            boundaryNodes.Add(road.ForwardNode.Uid);
        }
        var annotated=native?.Edges.Where(e=>NativeLaneGraph.Prefab(e) is not null).ToArray()
            ??new RoadJoinPriorityBuilder(incidentRoads,log,DescribeMissingConnection).Annotate(junctions??[]);
        prefabGeometry = native?.Edges ?? annotated;
        foreach (var group in annotated.GroupBy(p => (p.StartNodeUid, p.EndNodeUid)))
        {
            boundaryNodes.Add(group.Key.StartNodeUid);
            boundaryNodes.Add(group.Key.EndNodeUid);
            if (group.Count() != 1 || links.ContainsKey(group.Key)) ambiguous.Add(group.Key);
            else junctionLinks[group.Key] = group.First();
        }
    }

    private bool CanUse(Road road,bool forward)=>playerAccess?.Invoke(road,forward)!=false;

    private void AddIncidentRoad(ulong uid, Road road)
    {
        if (!incidentRoads.TryGetValue(uid, out var connected))
            incidentRoads[uid] = connected = new();
        connected.Add(road);
    }

    private void AddLink((ulong, ulong) key, Road road)
    {
        if (!links.TryAdd(key, road)) ambiguous.Add(key);
    }

    public IReadOnlyList<RouteEdge> GetPath(Vector3 position, Vector3 heading, RouteSnapshot route,
        RouteAvailability availability,int currentNodeIndex=0)
    {
        if (availability == RouteAvailability.None) {ResetObservedLanes();return CurrentRoad(position, heading);}
        if (availability != RouteAvailability.Available) return [];
        return MatchRoutePosition(position, heading, route, currentNodeIndex).Path;
    }

    /// <summary>Finds one live SDK route component and the player's coordinate on its published geometry.</summary>
    public (RouteComponent Path, double? AlongMeters) MatchRoutePosition(
        Vector3 position, Vector3 heading, RouteSnapshot route, int currentNodeIndex = 0)
    {
        var (path, along, _) = MatchRouteVisit(position, heading, route, currentNodeIndex);
        return (path, along);
    }

    internal (RouteComponent Path, double? AlongMeters, int? Visit) MatchRouteVisit(
        Vector3 position, Vector3 heading, RouteSnapshot route, int currentNodeIndex = 0)
    {
        (RouteComponent Path, double? AlongMeters, int? Visit) result = (RouteComponent.Empty, null, null);
        ObservedRouteLanes? selected=null;ObservedRouteLanes.Choice? choice=null;
        foreach (var chunk in GetRouteComponents(route))
        {
            int firstVisit = FirstLiveVisit(chunk, currentNodeIndex);
            if (!IsPositionOnPath(position, chunk, heading, firstVisit))continue;
            RouteComponent path=chunk;(int Visit, double Along)? match=null;
            if(observedLanes.TryGetValue(chunk,out var lanes))
            {
                path=lanes.Current;
                if(lanes.Propose(position,heading,firstVisit,matcher,edge=>IsPositionOnPath(position,[edge],heading,0)) is {} proposal
                    && matcher.MatchVisit(position,heading,proposal.Path,firstVisit,proposal.Visit) is {} onVisit)
                {
                    selected=lanes;choice=proposal;path=proposal.Path;match=onVisit;
                }
            }
            match??=matcher.MatchVisit(position,heading,path,firstVisit);
            if(match is not {} matched)continue;
            if (result.AlongMeters.HasValue) return (RouteComponent.Empty, null, null);
            result = (path, matched.Along, matched.Visit);
        }
        if(selected is not null && choice is not null)
            selected.Accept(choice);
        return result;
    }

    /// <summary>Locates a current SDK entry without clipping its full geometry component.</summary>
    public RouteComponentEntry? GetRouteEntry(RouteSnapshot route,int sourceNodeIndex)
    {
#if DEBUG
        if(sourceNodeIndex<0||sourceNodeIndex>=route.Nodes.Count)
            throw new NavigationContractException("The entry index must belong to the full ingress route.");
#endif
        var components=GetRouteComponents(route);
        foreach(var component in components)
        {
            double along=0;var visits=component.SourceNodeRanges;
            var path=observedLanes.TryGetValue(component,out var lanes)?lanes.Current:component;
            for(int i=0;i<component.Count;i++)
            {
                if(visits[i].Start==sourceNodeIndex)return new(path,i,along);
                along+=RouteGeometry.Length(path[i]);
            }
        }
        return null;
    }

    /// <summary>Nearby directed geometry, preserving the PPD's explicit junction connections.</summary>
    public IReadOnlyList<RouteEdge> GetNavigationGraph()
        => navigationGraph ??= roads.Where(r => r.Node is not null && r.ForwardNode is not null
                && !ambiguous.Contains((r.Node.Uid, r.ForwardNode.Uid)))
            .SelectMany(r => (CanUse(r,true)?new[]{Orient(r,r.Node.Uid)}:Array.Empty<RouteEdge>())
                .Concat(CanUse(r,false)?new[]{Orient(r,r.ForwardNode.Uid)}:Array.Empty<RouteEdge>()))
            .Concat(junctionLinks.Values).ToArray();
    /// <summary>
    /// Road distance is available only within one continuous route chunk. Across an unknown
    /// prefab, fallback is allowed only when both positions independently match a unique
    /// directed road on the ordered game route and the camera chunk is strictly later.
    /// </summary>
    public CameraCandidate MatchCamera(Vector3 position, Vector3 heading, MonitoredCamera camera,
        RouteSnapshot route, RouteAvailability availability)
    {
        var direct = Vector3.Distance(position, camera.MonitoringPosition);
        CameraCandidate Unknown(string reason = "Position or heading projection is ambiguous") => new(camera.Id, CameraApproach.Unknown, direct) { MatchFailure = reason };
        if (availability == RouteAvailability.None)
        {
            var path = CurrentRoad(position, heading);
            return IsPositionOnPath(camera.MonitoringPosition, path)
                ? matcher.Match(position, heading, camera, path, false)
                : Unknown("No active route: the monitoring point is outside the unique unavoidable connection chain, which may branch");
        }
        if (availability != RouteAvailability.Available) return Unknown();
        IReadOnlyList<RouteComponent> chunks = GetRouteComponents(route);
        if(observedLanes.Count>0)
        {
            if(MatchRoutePosition(position,heading,route).AlongMeters is null)return Unknown("The vehicle position on the current native path is ambiguous");
            chunks=chunks.Select(chunk=>observedLanes.TryGetValue(chunk,out var variants)?variants.Current:chunk).ToArray();
        }
        var playerChunks = chunks.Select((path, index) => (Path: path, Index: index))
            .Where(p => IsPositionOnPath(position, p.Path) && matcher.ProjectDistance(position, heading, p.Path).HasValue)
            .ToArray();
        var cameraChunks = chunks.Select((path, index) => (Path: path, Index: index))
            .Where(p => IsPositionOnPath(camera.MonitoringPosition, p.Path)
                && matcher.ProjectDistance(camera.MonitoringPosition, camera.TravelDirection, p.Path).HasValue)
            .ToArray();
        if (playerChunks.Length != 1) return Unknown($"The vehicle did not match a unique route road or junction ({playerChunks.Length} matches)");
        if (cameraChunks.Length != 1) return Unknown($"The monitoring point did not match a unique route direction ({cameraChunks.Length} matches)");
        var player = playerChunks[0];
        var monitor = cameraChunks[0];
        if (player.Index == monitor.Index)
            return matcher.Match(position, heading, camera, player.Path, true);
        if (monitor.Index < player.Index) return new(camera.Id, CameraApproach.Behind, direct);
        // The route can visit a physically nearby camera only after a long detour.
        // Unknown gaps do not erase the length of all the already known road pieces.
        double lowerBound = Math.Max(0, player.Path.Sum(PolylineLength)
            - matcher.ProjectDistance(position, heading, player.Path)!.Value);
        for (int i = player.Index + 1; i <= monitor.Index; i++)
        {
            lowerBound += Vector3.Distance(chunks[i - 1][^1].Points[^1], chunks[i][0].Points[0]);
            lowerBound += i == monitor.Index
                ? matcher.ProjectDistance(camera.MonitoringPosition, camera.TravelDirection, monitor.Path)!.Value
                : chunks[i].Sum(PolylineLength);
        }
        return new(camera.Id, CameraApproach.RouteAhead, direct)
        { RouteDistanceLowerBoundMeters = lowerBound };
    }

    /// <summary>Build topology once per directed UID sequence. Position only selects a cached component.</summary>
    public IReadOnlyList<RouteComponent> GetRouteComponents(RouteSnapshot route)
    {
        if(retries is null)return BuildRouteComponents(route);
        var ids=RouteStructureIdentity.Nodes(route);
        var meaning=(route.MayBeTruncated,route.ConfirmedGoalUid);
        if(cachedNodes is not null&&cachedNodes.SequenceEqual(ids)&&cachedRouteMeaning==meaning&&routeWaitScope==retries.ScopeVersion)return cachedChunks;
        routeRetry?.Dispose();
        routeWaitScope=retries.ScopeVersion;mapIssues.Clear();
        var operationKeys=new HashSet<MapObjectKey>();routeKeys=operationKeys;
        routeOperationKey="route-components:"+route.Revision+":"+meaning;
        routeQuery=context=>
        {
            var window=context.Snapshot;
            var diagnostics=new List<string>();
            using var query=new RoadPathSource(window,diagnostics.Add,retry:false);
            query.BuildRouteComponents(route);
            var value=query.CaptureRouteChunks(diagnostics);
            var keys=query.MapIssues.OfType<MissingMapObjects>().SelectMany(i=>i.Keys)
                .Concat(operationKeys.Where(k=>!context.Contains(k))).Distinct().ToArray();
            return new MapQueryResult<RouteChunks>(value,keys.Length==0?null:new MissingMapObjects(keys,"Route connections need native lookup keys."));
        };
        var operation=retries.Query(routeOperationKey,routeQuery);
        routeRetry=operation.Retry;
        var result=operation.Result.Value!;
#if DEBUG
        if(!ReferenceEquals(result.Window,sourceMap))throw new NavigationContractException("Route components and the consuming native graph must belong to the same adopted window.");
#endif
        cachedNodes=ids;
        cachedRouteMeaning=meaning;RouteStructureBuildCount++;cachedChunks=result.Chunks;
        PrepareObservedLanes();
        foreach(var issue in result.Issues)ReportMapIssue(issue);
        foreach(var message in result.Diagnostics)diagnosticLog?.Invoke(message);
        return cachedChunks;
    }
    private IReadOnlyList<RouteComponent> BuildRouteComponents(RouteSnapshot route)
    {
        var ids=RouteStructureIdentity.Nodes(route);
        var meaning=(route.MayBeTruncated,route.ConfirmedGoalUid);
        if(cachedNodes is not null&&cachedNodes.SequenceEqual(ids)&&cachedRouteMeaning==meaning)return cachedChunks;
        var chunks = new List<(List<RouteEdge> Roads, List<(int Start, int End)> Ranges)>();
        bool startChunk = true;
        for (int i = 1; i < ids.Length; i++)
        {
            int sdkStart=i-1;
            var key = (ids[i - 1], ids[i]);
            RouteEdge? directed = null;
            if(ambiguous.Contains(key)&&reportedAmbiguities.Add(key))
                diagnosticLog?.Invoke($"Route connection resolution failed: loaded objects have duplicate or conflicting connections, entrance={key.Item1:X16}, outlet={key.Item2:X16}.");
            if (!ambiguous.Contains(key))
            {
                // Exact SDK node UIDs establish route membership. Distance is only
                // a player-location search filter, not a limit on known route tails.
                if (links.TryGetValue(key, out var road)) directed = Orient(road, key.Item1);
                else if (junctionLinks.TryGetValue(key, out var junction)) directed = junction;
                else
                {
                    // An unmatched physical UID is not a PPD curve index or proof of an internal node.
                    // Preserve the legacy verified-span fallback, never skipping a known road boundary.
                    for (int next = i + 1; next < Math.Min(ids.Length, i + 16); next++)
                    {
                        if (boundaryNodes.Contains(ids[next - 1])) break;
                        var span = (ids[i - 1], ids[next]);
                        if (junctionLinks.TryGetValue(span, out junction) && !ambiguous.Contains(span))
                        { directed = junction; i = next; break; }
                    }
                }
            }
            if (directed is null)
            {
                // Verified transport has no ordinary road edge. It remains a
                // normal boundary between the two drivable route components.
                if(ferries?.Connects(key.Item1,key.Item2)==true||ferries?.TryPortPassage(key.Item1,key.Item2,out _)==true)
                {startChunk=true;continue;}
                if(ambiguous.Contains(key))ReportMapIssue(new MapQueryFailure(MapQueryFailureKind.Ambiguous,
                    $"Conflicting loaded route connections: {key.Item1:X16}/{key.Item2:X16}"));
                else
                {
                    var firstIssue=DescribeMissingConnection(key.Item1);
                    var secondIssue=key.Item2==key.Item1?firstIssue:DescribeMissingConnection(key.Item2);
                    // The unified provider can know a host node outside this
                    // active geometry window. Preserve its exact start anchor.
                    Vector3? anchor=sourceMap.Nodes.TryGetValue(key.Item1,out var seed)?seed.Position:firstIssue.QueryAnchor;
                    ReportMapIssue(firstIssue with{QueryAnchor=anchor});
                    if(key.Item2!=key.Item1)ReportMapIssue(secondIssue with{QueryAnchor=anchor});
                    if(firstIssue is not MissingMapObjects&&secondIssue is not MissingMapObjects
                        &&sourceMap.Nodes.TryGetValue(key.Item1,out var first)&&first is Node entry
                        &&sourceMap.Nodes.TryGetValue(key.Item2,out var second)&&second is Node exit)
                    {
                        validateMissingPrefabPassage?.Invoke(entry,exit);
                        if(reportedLoadedConnectionFailures.Add(key))
                            diagnosticLog?.Invoke($"Route connection resolution failed: loaded adjacent SDK nodes {key.Item1:X16} to {key.Item2:X16} have no verifiable driveable connection; start: {firstIssue.Reason}; end: {secondIssue.Reason}");
                    }
                }
                startChunk = true; continue;
            }
            if (directed.JunctionLaneDependency is { } dependency) ReportMapIssue(dependency);
            if (startChunk) { chunks.Add(([], [])); startChunk = false; }
            chunks[^1].Roads.Add(directed);
            chunks[^1].Ranges.Add((sdkStart, i));
        }
        cachedChunks = Array.AsReadOnly(chunks.Select(chunk => new RouteComponent(chunk.Roads, chunk.Ranges, route.Nodes.Count)).ToArray());
        cachedNodes=ids;cachedRouteMeaning=meaning;RouteStructureBuildCount++;
        foreach(var component in cachedChunks)DirectedPathMatcher.RegisterComponent(component);
        PrepareObservedLanes();
        return cachedChunks;
    }
    public void Dispose()=>routeRetry?.Dispose();

    private void PrepareObservedLanes()
    {
        observedLanes.Clear();
        foreach(var component in cachedChunks)
            if(ObservedRouteLanes.Create(component,rings) is {} lanes)observedLanes.Add(component,lanes);
    }

    internal void ResetObservedLanes()
    {
        foreach(var lanes in observedLanes.Values)lanes.Reset();
    }

    internal bool IsSameSdkComponent(RouteComponent first, RouteComponent second)
        => ReferenceEquals(first.SourceNodeRanges, second.SourceNodeRanges);

    public IReadOnlyList<int> SourceNodeIndices(RouteComponent component) => component.SourceNodeIndices;

    public int FirstLiveVisit(RouteComponent component, int currentNodeIndex) => component.FirstLiveVisit(currentNodeIndex);

    /// <summary>Uses all nearby roads so a parallel non-route road cannot borrow route geometry.</summary>
    public bool IsPositionOnPath(Vector3 position, IReadOnlyList<RouteEdge> path)
        => IsPositionOnPath(position, path, null, 0);

    private bool IsPositionOnPath(Vector3 position, IReadOnlyList<RouteEdge> path, Vector3? heading, int firstVisit)
    {
        if (firstVisit >= path.Count || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            return false;
        var nearby = roads.Where(r => r.Node is not null && r.ForwardNode is not null && Near(r, position))
            .Select(r => (Road: r, Score: Distance(position, [Orient(r, r.Node.Uid)])))
            .Where(p => p.Score < LateralTolerance(p.Road)).OrderBy(p => p.Score).ToArray();
        // A nearby clamped road endpoint is not ownership evidence inside a prefab.
        // Apply the same finite-path projection rule used when selecting the current road.
        var candidates = nearby.Where(p => HasProjection(position, Orient(p.Road, p.Road.Node.Uid)))
            .Take(3).ToArray();
        var live = path.Skip(firstVisit);
        if (candidates.Length == 0)
        {
            if (live.Where(p => p.Id.StartsWith("prefab:", StringComparison.Ordinal)
                    && (heading is null || p.LanePaths.Count == 0))
                .Any(p => HasProjection(position, p))) return true;
        }
        if (OwnsOrdinaryRoad()) return true;
        if (heading is not {} direction || !live.Any(edge => edge.LanePaths.Count > 0)) return false;

        prefabPositions ??= PrefabLanePositionIndex.For(prefabGeometry);
        var lanes = prefabPositions.Errors(position, direction, path, firstVisit, matcher);
        // Require separate physical evidence when a permitted parallel lane also fits.
        // The existing three-metre road-reference ambiguity band remains the fallback for
        // roads without a measured width. Native curves sharing an actual lane count once.
        if (!double.IsFinite(lanes.OnRoute) || lanes.OffRoute <= lanes.OnRoute + PrefabLanePositionIndex.LaneSeparation) return false;
        foreach (var (road, _) in nearby)
        {
            var sample = Orient(road, road.Node.Uid);
            var width = sample.ReferenceHalfWidthMeters;
            double footprint = width is > 0 && double.IsFinite(width.Value) ? width.Value : 3;
            bool Competes(bool forward)
            {
                var travel = forward ? direction : -direction;
                if (!CanUse(road, forward) || matcher.ProjectionError(position, travel, sample.Points, width) is not {} error)
                    return false;
                if (error <= lanes.OnRoute + PrefabLanePositionIndex.LaneSeparation) return true;
                if (RoadLaneAccess is not null && error <= lanes.OnRoute + 2 * footprint)
                {
                    anchoredLanes ??= new(incidentRoads, prefabPositions, RoadLaneAccess);
                    if (anchoredLanes.Locate(road, forward, sample.Points.Count - 1) is {} lane
                        && matcher.ProjectionError(position, travel, lane.Midline) is {} centerError)
                    {
                        double nearest = centerError - lane.OffsetUncertainty;
                        if (lane.StableCenter)
                        {
                            double margin = lanes.OnRoute <= PrefabLanePositionIndex.LaneSeparation
                                ? PrefabLanePositionIndex.CoordinateResolution(position) + lanes.SamplingError
                                : PrefabLanePositionIndex.LaneSeparation;
                            return nearest <= lanes.OnRoute + margin;
                        }
                        // Differing anchors bound the possible offsets. Use that bound only when
                        // even the nearest lane lies beyond the reference relative to the player.
                        if (nearest > error + PrefabLanePositionIndex.LaneSeparation)
                            return nearest <= lanes.OnRoute + PrefabLanePositionIndex.LaneSeparation;
                    }
                }
                return error <= lanes.OnRoute + footprint;
            }
            if (Competes(true) || Competes(false)) return false;
        }
        return true;

        bool OwnsOrdinaryRoad()
        {
            bool endpointsOnly = candidates.Length == 0;
            if (endpointsOnly)
            {
                // The outside wedge at a simple two-road bend may have only endpoint projections.
                candidates = nearby.Take(3).ToArray();
                if (candidates.Length < 2) return false;
            }
            if (endpointsOnly || candidates.Length > 1 && candidates[1].Score - candidates[0].Score < 3)
            {
                if (candidates.Length > 2 && candidates[2].Score - candidates[0].Score < 3
                    || !TryContinuousJoin(position, candidates[0].Road, candidates[1].Road, out var join))
                    return false;
                var first = candidates[0].Road.Uid.ToString("X16");
                var second = candidates[1].Road.Uid.ToString("X16");
                return live.Zip(live.Skip(1)).Any(pair =>
                    pair.First.EndNodeUid == join && pair.Second.StartNodeUid == join
                    && (pair.First.Id == first && pair.Second.Id == second
                        || pair.First.Id == second && pair.Second.Id == first));
            }
            var selectedId = candidates[0].Road.Uid.ToString("X16");
            return live.Any(road => StringComparer.Ordinal.Equals(road.Id, selectedId)
                && (heading is not {} travel || matcher.ProjectionError(position, travel, road.Points, road.ReferenceHalfWidthMeters).HasValue));
        }
    }

    private bool HasProjection(Vector3 position, RouteEdge road)
    {
        var nearest = road.Points.Zip(road.Points.Skip(1))
            .Where(p => Vector3.DistanceSquared(p.First, p.Second) > .000001f)
            .OrderBy(p => SegmentDistance(position, p.First, p.Second)).FirstOrDefault();
        var tangent = nearest.Second - nearest.First;
        return matcher.ProjectDistance(position, tangent, [road]).HasValue
            || matcher.ProjectDistance(position, -tangent, [road]).HasValue;
    }

    private IReadOnlyList<RouteEdge> CurrentRoad(Vector3 position, Vector3 heading)
    {
        if(routeQuery is not null)
        {
            // Switching to no-navigation matching must not attach a new local
            // camera dependency to the previous SDK route operation.
            routeRetry?.Dispose();routeRetry=null;routeQuery=null;routeKeys=null;routeOperationKey=null;
            cachedNodes=null;cachedChunks=[];mapIssues.Clear();
        }
        var candidates = roads.Where(r => r.Node is not null && r.ForwardNode is not null && Near(r, position))
            .Select(r => (Road: r, Sample: Orient(r, r.Node.Uid)))
            // Clamped distance to a road endpoint is not proof that the vehicle has
            // entered that road: it may still be on the junction immediately before it.
            .Where(p => matcher.ProjectDistance(position, heading, [p.Sample]).HasValue
                || matcher.ProjectDistance(position, -heading, [p.Sample]).HasValue)
            .Select(p => (p.Road, p.Sample, Score: Distance(position, [p.Sample])))
            .Where(p => p.Score < LateralTolerance(p.Road)).OrderBy(p => p.Score).Take(3).ToArray();
        if (candidates.Length == 0)
        {
            var junctions = junctionLinks.Values.Where(p => !p.ReturnsToEntry&&!ambiguous.Contains((p.StartNodeUid, p.EndNodeUid))
                && matcher.ProjectDistance(position, heading, [p]).HasValue)
                .Select(p => (Path: p, Error: Distance(position, [p]))).Where(p => p.Error < 12).ToArray();
            // Inside a junction, heading/projection may narrow the legal exits, but
            // several remaining exits are still a real choice without navigation.
            if (junctions.Length == 0 || junctions.Select(p => p.Path.EndNodeUid).Distinct().Count() != 1) return [];
            return Extend(junctions.MinBy(p => p.Error).Path, position);
        }
        var candidate = candidates[0];
        if (candidates.Length > 1 && candidates[1].Score - candidates[0].Score < 3)
        {
            if (candidates.Length > 2 && candidates[2].Score - candidates[0].Score < 3
                || !TryContinuousJoin(position, candidates[0].Road, candidates[1].Road, out var join)) return [];
            // Start with the incoming road so the unique continuation includes both
            // sides of this join. A U-turn or conflicting tangent is not certainty.
            var incoming = candidates.Take(2).Where(p =>
            {
                var atJoin = p.Road.Node.Uid == join ? p.Sample.Points[0] : p.Sample.Points[^1];
                var adjacent = p.Road.Node.Uid == join ? p.Sample.Points[1] : p.Sample.Points[^2];
                return Vector3.Dot(Vector3.Normalize(atJoin - adjacent), heading) >= .5f;
            }).ToArray();
            var outgoing = candidates.Take(2).Where(p =>
            {
                var atJoin = p.Road.Node.Uid == join ? p.Sample.Points[0] : p.Sample.Points[^1];
                var adjacent = p.Road.Node.Uid == join ? p.Sample.Points[1] : p.Sample.Points[^2];
                return Vector3.Dot(Vector3.Normalize(adjacent - atJoin), heading) >= .5f;
            }).ToArray();
            if (incoming.Length != 1 || outgoing.Length != 1 || incoming[0].Road.Uid == outgoing[0].Road.Uid) return [];
            candidate = incoming[0];
        }
        var nearest = candidate.Sample.Points.Zip(candidate.Sample.Points.Skip(1))
            .OrderBy(p => SegmentDistance(position, p.First, p.Second)).First();
        var tangent = Vector3.Normalize(nearest.Second - nearest.First);
        var start = Vector3.Dot(tangent, heading) >= 0 ? candidate.Road.Node.Uid : candidate.Road.ForwardNode.Uid;
        return CanUse(candidate.Road,start==candidate.Road.Node.Uid)?Extend(Orient(candidate.Road,start),position):[];
    }

    private IReadOnlyList<RouteEdge> Extend(RouteEdge current, Vector3 position)
    {
        var path = new List<RouteEdge> { current };
        var visited = new HashSet<ulong>();
        var visitedJunctions = new HashSet<string>(StringComparer.Ordinal);
        if (current.Id.StartsWith("prefab:", StringComparison.Ordinal)) visitedJunctions.Add(current.Id.Split(':')[1]);
        else if (ulong.TryParse(current.Id, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out var uid)) visited.Add(uid);
        double coveredAhead = DistanceToEnd(position, current);
        while (coveredAhead < 1000 && path.Count < 128)
        {
            incidentRoads.TryGetValue(current.EndNodeUid, out var connected);
            var successors = (connected ?? []).Where(r => r.Uid.ToString("X16") != current.Id
                &&CanUse(r,r.Node.Uid==current.EndNodeUid)).ToArray();
            if (successors.Length == 0)
            {
                var exits = junctionLinks.Values.Where(p => !p.ReturnsToEntry&&p.StartNodeUid == current.EndNodeUid
                    && !ambiguous.Contains((p.StartNodeUid, p.EndNodeUid))
                    && !visitedJunctions.Contains(p.Id.Split(':')[1])).ToArray();
                if (exits.Length != 1)
                {
                    if(exits.Length==0)ReportMapIssue(DescribeMissingConnection(current.EndNodeUid)
                        with{QueryAnchor=current.Points[^1]});
                    break;
                }
                var junction = exits[0];
                if (Vector3.Distance(current.ExitInterface, junction.EntryInterface) > 2) break;
                visitedJunctions.Add(junction.Id.Split(':')[1]);
                path.Add(junction);
                coveredAhead += PolylineLength(junction);
                current = junction;
                continue;
            }
            // Only a unique Road continuation can extend the proof of inevitability.
            if (successors.Length != 1 || !visited.Add(successors[0].Uid)) break;
            var next = Orient(successors[0], current.EndNodeUid);
            if (ambiguous.Contains((next.StartNodeUid, next.EndNodeUid))
                || Vector3.Distance(current.ExitInterface, next.EntryInterface) > 2) break;
            path.Add(next);
            coveredAhead += PolylineLength(next);
            current = next;
        }
        return path;
    }

    private bool TryContinuousJoin(Vector3 position, Road first, Road second, out ulong join)
    {
        join = 0;
        var shared = new[] { first.Node, first.ForwardNode }
            .Where(node => node.Uid == second.Node.Uid || node.Uid == second.ForwardNode.Uid).ToArray();
        if (shared.Length != 1 || Vector3.Distance(position, shared[0].Position) > 12
            || !incidentRoads.TryGetValue(shared[0].Uid, out var connected) || connected.Count != 2)
            return false;
        join = shared[0].Uid;
        return true;
    }

    private static double PolylineLength(RouteEdge road)
        => road.Points.Zip(road.Points.Skip(1)).Sum(p => (double)Vector3.Distance(p.First, p.Second));

    private static double DistanceToEnd(Vector3 position, RouteEdge road)
    {
        double offset = 0, bestAlong = 0, bestError = double.PositiveInfinity;
        foreach (var (a, b) in road.Points.Zip(road.Points.Skip(1)))
        {
            var delta = b - a;
            var length = delta.Length();
            if (length < .001f) continue;
            var t = Math.Clamp(Vector3.Dot(position - a, delta) / delta.LengthSquared(), 0, 1);
            var error = Vector3.Distance(position, a + delta * t);
            if (error < bestError) { bestError = error; bestAlong = offset + length * t; }
            offset += length;
        }
        return offset - bestAlong;
    }

    private static bool Near(Road road, Vector3 position)
        => Vector3.Distance(road.Node.Position, position) <= 800 || Vector3.Distance(road.ForwardNode.Position, position) <= 800;

    internal Func<Road, RoadNavigationData?>? RoadNavigation { get; init; }

    private RouteEdge Orient(Road road, ulong start)
    {
        if(preparedEdges is not null&&preparedEdges.TryGetValue(new(road.Uid.ToString("X16"),start,
            start==road.Node.Uid?road.ForwardNode.Uid:road.Node.Uid),out var prepared))return prepared;
        bool forward = start == road.Node.Uid;
        if (RoadNavigation?.Invoke(road) is {} navigation) return navigation.Edge(forward);
        if (!samples.TryGetValue(road.Uid, out var sample))
        {
            int count = Math.Clamp((int)Math.Ceiling(road.Length / 8), 16, 256);
            var points = Enumerable.Range(0, count + 1).Select(i => road.InterpolateCurve((float)i / count).Position).ToArray();
            sample = new(road.Uid.ToString("X16"), road.Node.Uid, road.ForwardNode.Uid, points)
            { RoadType = road.RoadType.ToString(),ReferenceHalfWidthMeters=roadHalfWidth?.Invoke(road) };
            samples.Add(road.Uid, sample);
        }
        return start == sample.StartNodeUid ? sample : sample with { StartNodeUid = sample.EndNodeUid, EndNodeUid = sample.StartNodeUid, Points = new ReversePointView(sample.Points) };
    }

    private double LateralTolerance(Road road)
    {
        var width=Orient(road,road.Node.Uid).ReferenceHalfWidthMeters;
        return width is {} w&&double.IsFinite(w)&&w>0?Math.Max(12,w):12;
    }

    private static double Distance(Vector3 point, IReadOnlyList<RouteEdge> path)
        => path.SelectMany(r => r.Points.Zip(r.Points.Skip(1))).Select(p => SegmentDistance(point, p.First, p.Second))
            .DefaultIfEmpty(double.PositiveInfinity).Min();

    private static double SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
    {
        var delta = b - a;
        float t = delta.LengthSquared() > 0 ? Math.Clamp(Vector3.Dot(p - a, delta) / delta.LengthSquared(), 0, 1) : 0;
        return Vector3.Distance(p, a + delta * t);
    }
}
