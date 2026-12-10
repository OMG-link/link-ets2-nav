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
    private sealed record ConfirmedPassage(int Index,RouteEdge? Edge,IReadOnlyList<PrefabLanePath> Reachable,Road? Road);
    private sealed record RouteChunks(GameMap Window,IReadOnlyList<RouteComponent> Chunks,
        IReadOnlyList<MapQueryIssue> Issues,IReadOnlyList<string> Diagnostics,int Start,int BlockedAt,
        IReadOnlyList<ConfirmedPassage> Passages,IReadOnlyList<int> Checked);
    private IReadOnlyList<ConfirmedPassage> confirmedPassages=[];
    internal IReadOnlyList<int> CheckedSdkPassages { get; private set; }=[];
    private RoadPathSource? previousWindow;
    private MapRetryContext? windowContext;
    internal void InheritRoute(RoadPathSource? previous)=>previousWindow=previous?.cachedNodes is not null?previous:null;
    private RouteChunks CaptureRouteChunks(IReadOnlyList<string> diagnostics)=>new(sourceMap,cachedChunks,mapIssues.ToArray(),
        diagnostics,cachedStart,blockedAt,confirmedPassages,CheckedSdkPassages);
    private readonly IMapRetryScheduler? retries;
    private readonly FerryJourneyIndex? ferries;
    private readonly bool confirmInOrder;
    private MapRetryHandle<RouteChunks>? routeRetry;
    private MapRetryHandle<bool>? actionRetry;
    private readonly HashSet<MapObjectKey> actionKeys = [];
    private string? routeOperationKey;
    private int cachedStart, blockedAt=int.MaxValue;
    private long routeWaitScope=-1;
    private long sdkOrigin,cachedSdkOrigin;
    internal void SetSdkOrigin(long firstNodeOrdinal)=>sdkOrigin=firstNodeOrdinal;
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
        if(!RecordMapIssue(issue) || issue is not MissingMapObjects missing || retries is null || routeOperationKey is null)
            return;
        actionKeys.UnionWith(missing.Keys);
        var lease=retries.WaitFor(routeOperationKey+":actions",missing,false,context=>
        {
            var remaining=actionKeys.Where(key=>!context.Contains(key)).ToArray();
            return remaining.Length==0 ? MapQueryResult<bool>.Ready(true)
                : new(false,new MissingMapObjects(remaining,"Navigation actions need native lookup keys."));
        });
        actionRetry?.Dispose();
        actionRetry=lease;
    }

    private bool RecordMapIssue(MapQueryIssue issue)
    {
        bool Same(MapQueryIssue existing)=>existing.Reason==issue.Reason&&existing.QueryAnchor==issue.QueryAnchor&&(existing,issue) switch
        {
            (MissingMapObjects a,MissingMapObjects b)=>a.Keys.SequenceEqual(b.Keys),
            (MapQueryFailure a,MapQueryFailure b)=>a.Kind==b.Kind,
            _=>false
        };
        if(mapIssues.Any(Same))return false;
        mapIssues.Add(issue);
        reportMapIssue?.Invoke(issue);
        return true;
    }
    private readonly HashSet<(ulong,ulong)> reportedAmbiguities = new();
    private readonly HashSet<(ulong,ulong)> reportedLoadedConnectionFailures = new();
    private ulong[]? cachedNodes;
    private (bool Truncated,ulong? Terminal) cachedRouteMeaning;
    public int RouteStructureBuildCount { get; private set; }
    private IReadOnlyList<RouteComponent> cachedChunks = [];
    private IReadOnlyList<RouteEdge>? navigationGraph;
    private readonly IReadOnlyDictionary<NativeRoadKey,RouteEdge>? preparedEdges;

    internal RoadPathSource(NearbyMapSnapshot window,Action<string>? log=null,bool retry=true,bool confirmInOrder=false)
        :this(window.Map,window.PrefabPaths,log,window.NativeGraph,
            playerAccess:window.Data is {} data?data.SpeedLimits.RoadPlayerAccess:null,
            missingConnection:window.MissingConnection,retries:retry?window.Retries:null,ferries:window.Ferries,confirmInOrder:confirmInOrder)
    {
        windowContext=new(window,0);
        if(window.Data is {} dataset)
        {
            RoadLaneAccess = dataset.SpeedLimits.RoadLanePlayerAccess;
            RoadNavigation = dataset.RoadNavigationForWindow;
            validateMissingPrefabPassage=(entry,exit)=>dataset.ValidateMissingPrefabPassage(window.Map,window.Companies,entry,exit);
        }
    }

    public RoadPathSource(GameMap map, IReadOnlyList<RouteEdge>? junctions = null,Action<string>? log=null,NativeLaneGraph? native=null,Func<Road,bool,bool?>? playerAccess=null,Func<Road,double?>? roadHalfWidth=null,
        Func<ulong,MapQueryIssue>? missingConnection=null,Action<MapQueryIssue>? reportMapIssue=null,IMapRetryScheduler? retries=null,FerryJourneyIndex? ferries=null,bool confirmInOrder=false)
    {
        this.retries=retries;this.ferries=ferries;this.confirmInOrder=confirmInOrder;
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
        }
        var annotated=native?.Edges.Where(e=>NativeLaneGraph.Prefab(e) is not null).ToArray()
            ??new RoadJoinPriorityBuilder(incidentRoads,log,DescribeMissingConnection).Annotate(junctions??[]);
        prefabGeometry = native?.Edges ?? annotated;
        foreach (var group in annotated.GroupBy(p => (p.StartNodeUid, p.EndNodeUid)))
        {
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
        if (availability == RouteAvailability.None) return CurrentRoad(position, heading);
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
        var (path, visit) = FindRouteVisit(position, heading, route, currentNodeIndex, requirePhysicalOwnership: true);
        return (path, visit is int found ? RouteGeometry.ProjectStation(path, found, position) : null, visit);
    }

    /// <summary>Locates a visit on the stable navigation route from its current position pointer for reference-line projection.</summary>
    internal (RouteComponent Path, int? Visit) LocateRouteVisit(
        Vector3 position, Vector3 heading, RouteSnapshot route, int currentNodeIndex)
        => FindRouteVisit(position, heading, route, currentNodeIndex, requirePhysicalOwnership: false);

    private (RouteComponent Path, int? Visit) FindRouteVisit(
        Vector3 position, Vector3 heading, RouteSnapshot route, int currentNodeIndex, bool requirePhysicalOwnership)
    {
        (RouteComponent Path, int? Visit) result = (RouteComponent.Empty, null);
        foreach (var chunk in GetRouteComponents(route,currentNodeIndex))
        {
            int firstVisit = FirstLiveVisit(chunk, currentNodeIndex);
            if (requirePhysicalOwnership && !IsPositionOnPath(position, chunk, heading, firstVisit) ||
                matcher.LocateVisit(position, heading, chunk, firstVisit) is not { } visit)
                continue;
            if (result.Visit.HasValue) return (RouteComponent.Empty, null);
            result = (chunk, visit);
        }
        return result;
    }

    internal (IReadOnlyList<RouteEdge> Path, int? Visit) LocateUnavoidableVisit(Vector3 position, Vector3 heading)
    {
        var path = CurrentRoad(position, heading);
        return (path, matcher.LocateVisit(position, heading, path));
    }

    /// <summary>Locates a current SDK entry without clipping its full geometry component.</summary>
    public RouteComponentEntry? GetRouteEntry(RouteSnapshot route,int sourceNodeIndex,int currentNodeIndex=0)
    {
#if DEBUG
        if(sourceNodeIndex<0||sourceNodeIndex>=route.Nodes.Count)
            throw new NavigationContractException("The entry index must belong to the full ingress route.");
#endif
        var components=GetRouteComponents(route,currentNodeIndex);
        foreach(var component in components)
        {
            double along=0;var visits=component.SourceNodeRanges;
            for(int i=0;i<component.Count;i++)
            {
                if(visits[i].Start==sourceNodeIndex)return new(component,i,along);
                along+=RouteGeometry.Length(component[i]);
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
        var chunks = GetRouteComponents(route);
        var playerMatch = MatchRouteVisit(position, heading, route);
        if (playerMatch.AlongMeters is not { } playerAlong)
            return Unknown("The vehicle did not match a unique route road or junction");
        var playerIndex = Enumerable.Range(0, chunks.Count).Single(i => ReferenceEquals(chunks[i], playerMatch.Path));
        var cameraChunks = chunks.Select((path, index) => (Path: path, Index: index))
            .Where(p => IsPositionOnPath(camera.MonitoringPosition, p.Path))
            .Select(p => (p.Index, Along: matcher.LocateVisit(camera.MonitoringPosition, camera.TravelDirection, p.Path) is { } visit
                ? RouteGeometry.ProjectStation(p.Path, visit, camera.MonitoringPosition) : null))
            .Where(p => p.Along.HasValue).ToArray();
        if (cameraChunks.Length != 1) return Unknown($"The monitoring point did not match a unique route direction ({cameraChunks.Length} matches)");
        var monitor = cameraChunks[0];
        if (playerIndex == monitor.Index)
        {
            double distance = monitor.Along!.Value - playerAlong;
            return new(camera.Id, distance > 0 ? CameraApproach.RouteAhead : CameraApproach.Behind, direct, distance);
        }
        if (monitor.Index < playerIndex) return new(camera.Id, CameraApproach.Behind, direct);
        // The route can visit a physically nearby camera only after a long detour.
        // Unknown gaps do not erase the length of all the already known road pieces.
        double lowerBound = Math.Max(0, playerMatch.Path.Sum(RouteGeometry.Length) - playerAlong);
        for (int i = playerIndex + 1; i <= monitor.Index; i++)
        {
            lowerBound += Vector3.Distance(chunks[i - 1][^1].Points[^1], chunks[i][0].Points[0]);
            lowerBound += i == monitor.Index
                ? monitor.Along!.Value
                : chunks[i].Sum(RouteGeometry.Length);
        }
        return new(camera.Id, CameraApproach.RouteAhead, direct)
        { RouteDistanceLowerBoundMeters = lowerBound };
    }

    /// <summary>Build topology once per directed UID sequence. Position only selects a cached component.</summary>
    public IReadOnlyList<RouteComponent> GetRouteComponents(RouteSnapshot route) => GetRouteComponents(route,0);

    internal IReadOnlyList<RouteComponent> GetRouteComponents(RouteSnapshot route,int currentNodeIndex)
    {
        var ids=RouteStructureIdentity.Nodes(route);
        var meaning=(route.MayBeTruncated,route.ConfirmedGoalUid);
        bool sameScope=retries is null||routeWaitScope==retries.ScopeVersion;
        if(sameScope&&Cached(ids,meaning,currentNodeIndex))return cachedChunks;
        var previous=previousWindow??this;
        previousWindow=null;
        var progress=confirmInOrder&&(retries is null||previous.routeWaitScope==retries.ScopeVersion)
            ?previous.ConfirmedPrefix(ids,meaning,currentNodeIndex,sdkOrigin):null;
        if(retries is null)return BuildRouteComponents(route,currentNodeIndex,progress);
        routeRetry?.Dispose();
        actionRetry?.Dispose();
        actionKeys.Clear();
        routeWaitScope=retries.ScopeVersion;
        mapIssues.Clear();
        long origin=sdkOrigin;
        routeOperationKey="route-components:"+route.Revision+":"+meaning+":"+origin+":"+currentNodeIndex+":"+confirmInOrder;
        var operation=retries.Query(routeOperationKey,context=>
        {
            var diagnostics=new List<string>();
            using var query=new RoadPathSource(context.Snapshot,diagnostics.Add,retry:false,confirmInOrder:confirmInOrder);
            query.SetSdkOrigin(origin);
            query.BuildRouteComponents(route,currentNodeIndex,progress);
            var value=query.CaptureRouteChunks(diagnostics);
            progress=value;
            var keys=value.Issues.OfType<MissingMapObjects>().SelectMany(issue=>issue.Keys).ToArray();
            return new MapQueryResult<RouteChunks>(value,keys.Length==0?null:new MissingMapObjects(keys,"The first unconfirmed route passage needs native lookup keys."));
        });
        routeRetry=operation.Retry;
        var result=operation.Result.Value!;
#if DEBUG
        if(!ReferenceEquals(result.Window,sourceMap))throw new NavigationContractException("Route components and the consuming native graph must belong to the same adopted window.");
#endif
        cachedNodes=ids;
        cachedRouteMeaning=meaning;
        cachedSdkOrigin=sdkOrigin;
        cachedStart=result.Start;
        blockedAt=result.BlockedAt;
        RouteStructureBuildCount++;
        cachedChunks=result.Chunks;
        confirmedPassages=result.Passages;
        CheckedSdkPassages=result.Checked;
        foreach(var issue in result.Issues)RecordMapIssue(issue);
        foreach(var message in result.Diagnostics)diagnosticLog?.Invoke(message);
        return cachedChunks;
    }

    private RouteChunks? ConfirmedPrefix(ulong[] ids,(bool,ulong?) meaning,int current,long origin)
    {
        long shift=origin-cachedSdkOrigin;
        if(cachedNodes is null||shift<0||shift>=cachedNodes.Length
            ||cachedStart>current+shift||current+shift>blockedAt)return null;
        int oldIndex=(int)shift, start=Math.Max(0,cachedStart-oldIndex);
        int common=start;
        while(common<ids.Length&&common+oldIndex<cachedNodes.Length&&ids[common]==cachedNodes[common+oldIndex])common++;
        if(common==start)return null;
        var prior=CaptureRouteChunks([]);
        bool sameRoute=oldIndex==0&&common==ids.Length&&common==cachedNodes.Length&&cachedRouteMeaning==meaning;
        if(sameRoute)return prior;
        bool sameWait=blockedAt+1L<common+oldIndex;
        return prior with
        {
            Chunks=[],
            Start=start,
            Passages=prior.Passages.SkipWhile(passage=>passage.Index<oldIndex+start)
                .TakeWhile(passage=>passage.Index+1<common+oldIndex)
                .Select(passage=>passage with{Index=passage.Index-oldIndex}).ToArray(),
            BlockedAt=sameWait?blockedAt-oldIndex:int.MaxValue,
            Issues=sameWait?prior.Issues:[]
        };
    }

    private bool Cached(ulong[] ids,(bool,ulong?) meaning,int current)
        => cachedNodes is not null && cachedSdkOrigin==sdkOrigin && cachedNodes.SequenceEqual(ids) && cachedRouteMeaning==meaning
            && cachedStart<=current && current<=blockedAt;

    private IReadOnlyList<RouteComponent> BuildRouteComponents(RouteSnapshot route,int currentNodeIndex,RouteChunks? previous=null)
    {
        var ids=RouteStructureIdentity.Nodes(route);
        var meaning=(route.MayBeTruncated,route.ConfirmedGoalUid);
        if(Cached(ids,meaning,currentNodeIndex))return cachedChunks;
        mapIssues.Clear();
        cachedStart=0;
        blockedAt=int.MaxValue;
        var chunks = new List<(List<RouteEdge> Roads, List<(int Start, int End)> Ranges)>();
        bool startChunk = true;
        IReadOnlyList<PrefabLanePath> reachableLanes=[];
        var passages=new List<ConfirmedPassage>();
        var checkedPassages=new List<int>();
        if(previous is not null)cachedStart=previous.Start;
        var reusable=previous?.Passages.ToDictionary(passage=>passage.Index);
        var transportVisits=(ferries?.OnRoute(route)??[]).SelectMany(leg=>
            Enumerable.Range(leg.EntranceIndex,leg.ExitIndex-leg.EntranceIndex)).ToHashSet();
        for (int i = cachedStart+1; i < ids.Length; i++)
        {
            int sdkStart=i-1;
            var key = (ids[i - 1], ids[i]);
            RouteEdge? directed = null;
            Road? nativeRoad=null;
            var prior=reusable?.GetValueOrDefault(sdkStart);
            if(ambiguous.Contains(key)&&reportedAmbiguities.Add(key))
                diagnosticLog?.Invoke($"Route connection resolution failed: loaded objects have duplicate or conflicting connections, entrance={key.Item1:X16}, outlet={key.Item2:X16}.");
            if (!ambiguous.Contains(key))
            {
                // Exact SDK node UIDs establish route membership. Distance is only
                // a player-location search filter, not a limit on known route tails.
                if (links.TryGetValue(key, out nativeRoad))
                    directed=ReferenceEquals(nativeRoad,prior?.Road)?prior!.Edge:Orient(nativeRoad,key.Item1);
                else if (junctionLinks.TryGetValue(key, out var junction)) directed = junction;
            }
            bool transport=directed is null&&(transportVisits.Contains(sdkStart)||ferries?.Connects(key.Item1,key.Item2)==true||ferries?.TryPortPassage(key.Item1,key.Item2,out _)==true);
            if(prior is not null
                && (prior.Edge is null ? transport : directed is not null&&RoutePassageEvidence.SameGeometry(prior.Edge,directed)
                    &&(startChunk||reachableLanes.Count==0||directed.LanePaths.Count==0
                        ||reachableLanes[0].PrefabUid==directed.LanePaths[0].PrefabUid
                        ||RoutePassageEvidence.SameSeam(prior.Edge.LanePaths[0].LaneSeams,directed.LanePaths[0].LaneSeams,key.Item1))))
            {
                if(directed is not null)
                {
                    var oldEdge=prior.Edge!;
                    var edge=RoutePassageEvidence.SameActions(oldEdge,directed)?oldEdge:directed;
                    Append(edge,sdkStart,i);
                    reachableLanes=ReferenceEquals(oldEdge,directed)?prior.Reachable:
                        directed.LanePaths.Where((lane,index)=>prior.Reachable.Contains(oldEdge.LanePaths[index])).ToArray();
                    if(!ReferenceEquals(edge,oldEdge))prior=prior with{Edge=edge,Reachable=reachableLanes};
                    if(!ReferenceEquals(prior.Road,nativeRoad))prior=prior with{Road=nativeRoad};
                }
                else {startChunk=true;reachableLanes=[];}
                passages.Add(prior);
                continue;
            }
            bool prefixUnchanged=reusable is not null;
            reusable=null;
            if(prefixUnchanged&&previous is {BlockedAt:var blocked}&&blocked==sdkStart
                &&previous.Issues.OfType<MissingMapObjects>().Any()
                &&!previous.Issues.OfType<MissingMapObjects>().SelectMany(issue=>issue.Keys).Any(Contains))
            {
                blockedAt=sdkStart;
                foreach(var issue in previous.Issues)RecordMapIssue(issue);
                break;
            }
            checkedPassages.Add(sdkStart);
            MapQueryIssue? laneIssue=null;
            bool proved = directed is not null && (!confirmInOrder || ConfirmLanes(directed,out laneIssue));
            if (!proved)
            {
                // The departure and arrival ports are confirmed route boundaries.
                if(transport)
                {passages.Add(new(sdkStart,null,[],null));startChunk=true;reachableLanes=[];continue;}
                if(confirmInOrder&&sdkStart<currentNodeIndex)
                {
                    // Skip already driven passages with missing map geometry. The stable route retains their nodes.
                    chunks.Clear();passages.Clear();startChunk=true;reachableLanes=[];
                    cachedStart=currentNodeIndex;i=currentNodeIndex;continue;
                }
                if(confirmInOrder)blockedAt=sdkStart;
                if(laneIssue is not null)RecordMapIssue(laneIssue);
                else if(ambiguous.Contains(key))RecordMapIssue(new MapQueryFailure(MapQueryFailureKind.Ambiguous,
                    $"Conflicting loaded route connections: {key.Item1:X16}/{key.Item2:X16}"));
                else ReportMissingPassage(key);
                if(confirmInOrder)break;
                startChunk=true;continue;
            }
            if(!confirmInOrder && directed!.JunctionLaneDependency is {} dependency)RecordMapIssue(dependency);
            Append(directed!,sdkStart,i);
            passages.Add(new(sdkStart,directed,reachableLanes,nativeRoad));
        }
        confirmedPassages=passages.ToArray();
        CheckedSdkPassages=checkedPassages.ToArray();
        cachedChunks=Array.AsReadOnly(chunks.Select(chunk=>previous?.Chunks.FirstOrDefault(old=>old.Count==chunk.Roads.Count
            &&old.SourceNodeRanges.SequenceEqual(chunk.Ranges)&&old.Zip(chunk.Roads).All(pair=>ReferenceEquals(pair.First,pair.Second)))
            ??new RouteComponent(chunk.Roads,chunk.Ranges,route.Nodes.Count)).ToArray());

        void Append(RouteEdge edge,int start,int end)
        {
            if(startChunk){chunks.Add(([],[]));startChunk=false;}
            chunks[^1].Roads.Add(edge);
            chunks[^1].Ranges.Add((start,end));
        }
        cachedNodes=ids;cachedRouteMeaning=meaning;cachedSdkOrigin=sdkOrigin;RouteStructureBuildCount++;
        return cachedChunks;

        bool ConfirmLanes(RouteEdge edge,out MapQueryIssue? issue)
        {
            issue=null;
            if(!NavigationManeuverDetector.HasPassageGeometry(edge))
            {
                issue=new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,
                    $"SDK passage {edge.StartNodeUid:X16}/{edge.EndNodeUid:X16} has invalid route geometry.")
                    {QueryAnchor=edge.EntryInterface};
                return false;
            }
            if(startChunk||reachableLanes.Count==0||edge.LanePaths.Count==0||edge.ReturnsToEntry
                ||reachableLanes[0].EntryNodeUid==reachableLanes[0].ExitNodeUid)
            {reachableLanes=edge.LanePaths;return true;}
            var prior=reachableLanes;
            if(prior[0].PrefabUid!=edge.LanePaths[0].PrefabUid
                &&(edge.LanePaths[0].LaneSeams??prior[0].LaneSeams) is {} seams)
            {
                if(seams.Get(edge.StartNodeUid).Issue is {} seamIssue){issue=seamIssue;return false;}
                if(!ReferenceEquals(prior[0].LaneSeams,seams))
                    prior=prior.Select(lane=>lane with{LaneSeams=seams}).ToArray();
            }
            reachableLanes=edge.LanePaths.Where(to=>prior.Any(from=>LaneRouteConnections.Between(from,to,adjacent:true).Possible)).ToArray();
            if(reachableLanes.Count>0)return true;
            issue=new MapQueryFailure(MapQueryFailureKind.UnresolvedReference,
                $"No continuous native lane reaches SDK passage {edge.StartNodeUid:X16}/{edge.EndNodeUid:X16}.")
                {QueryAnchor=edge.EntryInterface};
            return false;
        }
    }

    private bool Contains(MapObjectKey key)=>windowContext?.Contains(key)??(key.Kind switch
    {
        MapObjectKind.Node=>sourceMap.Nodes.TryGetValue(key.Uid,out var node)&&node is Node,
        MapObjectKind.Item=>sourceMap.MapItems.ContainsKey(key.Uid),
        _=>true
    });

    private void ReportMissingPassage((ulong From,ulong To) key)
    {
        var firstIssue=DescribeMissingConnection(key.From);
        var secondIssue=key.To==key.From?firstIssue:DescribeMissingConnection(key.To);
        var from=sourceMap.Nodes.TryGetValue(key.From,out var rawFrom)?rawFrom as Node:null;
        var to=sourceMap.Nodes.TryGetValue(key.To,out var rawTo)?rawTo as Node:null;
        var anchor=from?.Position??firstIssue.QueryAnchor;
        if(confirmInOrder && (from is null || to is null))
        {
            if(from is null)RecordMapIssue(firstIssue with {QueryAnchor=anchor});
            if(to is null&&key.To!=key.From)RecordMapIssue(secondIssue with {QueryAnchor=anchor});
            return;
        }
        if(from is not null&&to is not null)
        {
            var owners=new[]{from.BackwardItem?.Uid,from.ForwardItem?.Uid}
                .Intersect(new[]{to.BackwardItem?.Uid,to.ForwardItem?.Uid}).OfType<ulong>().ToArray();
            if(owners.Length>0)
            {
                var keys=new HashSet<MapObjectKey>();
                foreach(var owner in owners)
                {
                    if(!sourceMap.MapItems.TryGetValue(owner,out var item))keys.Add(new(MapObjectKind.Item,owner));
                    else foreach(var endpoint in HostMapView.NodesOf(item))
                        if(!sourceMap.Nodes.TryGetValue(endpoint.Uid,out var node)||node is not Node)keys.Add(new(MapObjectKind.Node,endpoint.Uid));
                }
                if(keys.Count>0)
                {
                    RecordMapIssue(new MissingMapObjects(keys,$"SDK passage {key.From:X16}/{key.To:X16} needs its native map objects.")
                        {QueryAnchor=anchor});
                    return;
                }
                // Missing objects on unrelated adjacent branches cannot resolve this loaded passage.
                ReportLoadedFailure(from,to,firstIssue,secondIssue);
                return;
            }
        }
        if(firstIssue is MissingMapObjects||secondIssue is MissingMapObjects)
        {
            if(firstIssue is MissingMapObjects)RecordMapIssue(firstIssue with {QueryAnchor=anchor});
            if(secondIssue is MissingMapObjects&&key.To!=key.From)RecordMapIssue(secondIssue with {QueryAnchor=anchor});
        }
        else if(from is not null&&to is not null)ReportLoadedFailure(from,to,firstIssue,secondIssue);
        else RecordMapIssue(firstIssue with {QueryAnchor=anchor});
    }

    private void ReportLoadedFailure(Node from,Node to,MapQueryIssue first,MapQueryIssue second)
    {
        validateMissingPrefabPassage?.Invoke(from,to);
        string message=$"Route connection resolution failed: loaded adjacent SDK nodes {from.Uid:X16} to {to.Uid:X16} have no verifiable driveable connection; start: {first.Reason}; end: {second.Reason}";
        RecordMapIssue(new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,message){QueryAnchor=from.Position});
        if(reportedLoadedConnectionFailures.Add((from.Uid,to.Uid)))diagnosticLog?.Invoke(message);
    }

    public void Dispose()
    {
        routeRetry?.Dispose();
        actionRetry?.Dispose();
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
        var nearby = RoadCandidates(position).OrderBy(candidate => candidate.Score).ToArray();
        // A nearby clamped road endpoint is not ownership evidence inside a prefab.
        // Apply the same finite-path projection rule used when selecting the current road.
        var candidates = nearby.Where(p => HasProjection(position, p.Sample))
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
        foreach (var (road, sample, _) in nearby)
        {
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
        var points = SampledGeometry.Expand(road.Points);
        var sampled = road with { Points = points };
        if (RouteGeometry.ProjectOnEdge(sampled, position) is not { } nearest) return false;
        var tangent = points[nearest.Segment + 1] - points[nearest.Segment];
        return matcher.ProjectDistance(position, tangent, [sampled]).HasValue
            || matcher.ProjectDistance(position, -tangent, [sampled]).HasValue;
    }

    private IReadOnlyList<RouteEdge> CurrentRoad(Vector3 position, Vector3 heading)
    {
        if(routeOperationKey is not null)
        {
            // Switching to no-navigation matching must not attach a new local
            // camera dependency to the previous SDK route operation.
            Dispose();routeRetry=null;actionRetry=null;actionKeys.Clear();routeOperationKey=null;
            cachedNodes=null;cachedChunks=[];mapIssues.Clear();
        }
        var candidates = RoadCandidates(position)
            // Clamped distance to a road endpoint is not proof that the vehicle has
            // entered that road: it may still be on the junction immediately before it.
            .Where(p => matcher.ProjectDistance(position, heading, [p.Sample]).HasValue
                || matcher.ProjectDistance(position, -heading, [p.Sample]).HasValue)
            .OrderBy(p => p.Score).Take(3).ToArray();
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
                coveredAhead += RouteGeometry.Length(junction);
                current = junction;
                continue;
            }
            // Only a unique Road continuation can extend the proof of inevitability.
            if (successors.Length != 1 || !visited.Add(successors[0].Uid)) break;
            var next = Orient(successors[0], current.EndNodeUid);
            if (ambiguous.Contains((next.StartNodeUid, next.EndNodeUid))
                || Vector3.Distance(current.ExitInterface, next.EntryInterface) > 2) break;
            path.Add(next);
            coveredAhead += RouteGeometry.Length(next);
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

    private static double DistanceToEnd(Vector3 position, RouteEdge road)
    {
        return RouteGeometry.Length(road) - (RouteGeometry.ProjectOnEdge(road, position)?.Along ?? 0);
    }

    private IEnumerable<(Road Road, RouteEdge Sample, double Score)> RoadCandidates(Vector3 position)
    {
        foreach (var road in roads)
        {
            if (road.Node is null || road.ForwardNode is null || !Near(road, position)) continue;
            var edge = Orient(road, road.Node.Uid);
            double width = LateralTolerance(edge);
            if (edge.Geometry is { } geometry)
            {
                var (minimum, maximum) = geometry.Bounds;
                if (position.X < minimum.X - width || position.X > maximum.X + width
                    || position.Y < minimum.Y - width || position.Y > maximum.Y + width
                    || position.Z < minimum.Z - width || position.Z > maximum.Z + width) continue;
            }
            var sampled = edge with { Points = SampledGeometry.Expand(edge.Points) };
            var nearest = RouteGeometry.ProjectOnEdge(sampled, position);
            if (nearest is not { } projection) continue;
            var point = Vector3.Lerp(sampled.Points[projection.Segment], sampled.Points[projection.Segment + 1],
                (float)projection.Fraction);
            double score = Vector3.Distance(point, position);
            if (score < width) yield return (road, sampled, score);
        }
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
            var points = new UniformCurveGeometry(count, i => road.InterpolateCurve((float)i / count).Position);
            sample = new(road.Uid.ToString("X16"), road.Node.Uid, road.ForwardNode.Uid, points)
            { RoadType = road.RoadType.ToString(),ReferenceHalfWidthMeters=roadHalfWidth?.Invoke(road) };
            samples.Add(road.Uid, sample);
        }
        return start == sample.StartNodeUid ? sample : sample with { StartNodeUid = sample.EndNodeUid, EndNodeUid = sample.StartNodeUid, Points = new ReversedGeometry((SampledGeometry)sample.Points) };
    }

    private static double LateralTolerance(RouteEdge road)
    {
        var width=road.ReferenceHalfWidthMeters;
        return width is {} w&&double.IsFinite(w)&&w>0?Math.Max(12,w):12;
    }

    private static double Distance(Vector3 point, IReadOnlyList<RouteEdge> path)
    {
        double nearest = double.PositiveInfinity;
        foreach (var edge in path)
        {
            var points = SampledGeometry.Expand(edge.Points);
            int seam = 0;
            for (int i = 1; i < points.Count; i++)
                if (!RouteGeometry.AtSeam(edge.SegmentStarts, i, ref seam))
                    nearest = Math.Min(nearest, SegmentDistance(point, points[i - 1], points[i]));
        }
        return nearest;
    }

    private static double SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
    {
        var delta = b - a;
        float t = delta.LengthSquared() > 0 ? Math.Clamp(Vector3.Dot(p - a, delta) / delta.LengthSquared(), 0, 1) : 0;
        return Vector3.Distance(p, a + delta * t);
    }
}
