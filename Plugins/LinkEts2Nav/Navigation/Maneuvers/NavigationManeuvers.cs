using System.Numerics;
using LinkEts2Nav.Map;
using LinkEts2Nav.Core.Guidance;

namespace LinkEts2Nav.Core;

public enum ManeuverKind { TurnLeft, TurnRight, KeepLeft, KeepRight, Straight, UTurn, MergeLeft, MergeRight, EnterRoundabout, ExitRoundabout, PassRoundaboutExit, ChooseLanes, Destination, BoardFerry, RearLeft, RearRight, Merge, ApproachTollGate, ApproachBorderStation }

public sealed record NavigationUnresolvedSpan(double StartMeters,double EndMeters)
{
    public bool NeedsMapObjects { get; init; }
}

public enum NavigationAnnouncementMode { Normal, Silent, DistancePreview, SilentPassage }
public enum NavigationJunctionKind { Ordinary, Ramp }

[Flags]
public enum NavigationSide { None = 0, Left = 1, Right = 2 }

public static class NavigationManeuverDirections
{
    public static NavigationSide Side(NavigationManeuver maneuver)
        =>maneuver.Kind==ManeuverKind.ChooseLanes?maneuver.ForkInstruction?.Side??NavigationSide.None:Side(maneuver.Kind);

    public static NavigationSide Side(ManeuverKind kind) => kind switch
    {
        ManeuverKind.TurnLeft or ManeuverKind.KeepLeft or ManeuverKind.MergeLeft or ManeuverKind.RearLeft => NavigationSide.Left,
        ManeuverKind.TurnRight or ManeuverKind.KeepRight or ManeuverKind.MergeRight or ManeuverKind.RearRight => NavigationSide.Right,
        _ => NavigationSide.None
    };
}

public sealed record NavigationManeuver(string Id, ManeuverKind Kind, double DistanceMeters,
    string EntryId, string ExitId)
{
    /// <summary>The confirmed physical entry relative to the same origin as the action point.</summary>
    public double? EntryDistanceMeters { get; init; }
    /// <summary>Multiple connection curves inside one prefab share this physical-junction group.</summary>
    public string? JunctionId { get; init; }
    /// <summary>The action selects a route through a countable junction.</summary>
    public bool UseJunctionOrdinal { get; init; }
    public NavigationJunctionKind JunctionKind { get; init; }=NavigationJunctionKind.Ordinary;
    public bool IsMinorStraight { get; init; }
    /// <summary>Other legal outlets reachable from this visit's entrance, relative to the straight continuation.</summary>
    public NavigationSide StraightExitSides { get; init; }
    internal bool StraightExitSidesPending { get; init; }
    /// <summary>Selected route position where this action's physical component ends, relative to the player.</summary>
    public double? EndDistanceMeters { get; init; }
    /// <summary>Optional common playback series; event IDs remain distinct for reconciliation.</summary>
    public string? SpeechSequenceId { get; init; }
    /// <summary>The sequence ID includes the original source-node index in the complete SDK route.</summary>
    internal bool HasSdkVisitIdentity { get; init; }
    /// <summary>Physical component entrance relative to the player, shared by all points of one visit.</summary>
    public double? SpeechSequenceStartDistanceMeters { get; init; }
    public double SpeechSequenceOrder { get; init; }
    public NavigationAnnouncementMode AnnouncementMode { get; init; }
    /// <summary>Optional action-specific wording; distance scheduling remains shared.</summary>
    public string? Instruction { get; init; }
    /// <summary>Direction and required lanes at the stopping or conflict boundary of a junction.</summary>
    public string? JunctionLaneInstruction { get; init; }
    public string? NearInstruction { get; init; }
    public string? ExecutionInstruction { get; init; }
    public string? DestinationCompanyName { get; init; }
    internal string? DestinationCompanyCandidate { get; init; }
    public NamedSpeech? PlaceSpeech { get; init; }
    public bool ExecutionOnly { get; init; }
    internal SdkPassageSpeechEnd? SdkPassageEnd { get; init; }
    internal long? PlanningVisitOrdinal { get; init; }
    /// <summary>False when an adjacent prefab, rather than an explicit approach road, precedes this decision.</summary>
    public bool HasSeparateApproachRoad { get; init; } = true;
    /// <summary>True when a straight decision explicitly continues the main road.</summary>
    public bool IsMainRoadContinuation { get; init; }
    public RoadForkInstruction? ForkInstruction { get; init; }
    /// <summary>Proven lane-change interval relative to the player; the action anchor is at ten percent from its start, capped at 200m before its end.</summary>
    public LaneActionInterval? ApproachInterval { get; init; }
}

internal enum JunctionNoActionReason
{
    AlreadyEntered,
    SoleForwardOutlet,
    SoleOutletFollowsNativeLanes,
    NativeReturnDoesNotReverseHeading
}

/// <summary>
/// Derives instructions from a continuous directed route and its legal outgoing connections.
/// Own one detector on a serialized loop. Graph snapshots must be immutable; their lookup
/// index is cached by reference. Geometry cannot identify lanes or a roundabout exit number.
/// </summary>
public sealed class NavigationManeuverDetector
{
    internal ComponentManeuverPlanner Components {get;}=new();
    internal Func<ulong,LinkEts2Nav.Map.MapQueryIssue>? MissingConnection {get;set;}
    internal IReadOnlyList<NavigationUnresolvedSpan> OrdinaryUnresolvedSpans=>UnresolvedSpans.Except(Components.Unresolved).ToArray();
    internal IReadOnlyDictionary<int, JunctionNoActionReason> JunctionNoActions { get; private set; } =
        new Dictionary<int, JunctionNoActionReason>();
    public IReadOnlyList<RoadForkDiagnostic> ForkDiagnostics { get; private set; }=[];
    public IReadOnlyList<NavigationUnresolvedSpan> UnresolvedSpans { get; private set; }=[];
    internal IReadOnlyList<(int Visit,NavigationManeuver Action)> VisitActions { get; private set; }=[];
    internal IReadOnlyList<(int Visit,NavigationUnresolvedSpan Span,bool Ordinary)> VisitUnresolved { get; private set; }=[];
    internal IReadOnlyList<RoutePlanningDiagnostic> VisitFailures { get; private set; }=[];
    internal IReadOnlyList<(int Visit,MapQueryIssue Issue)> VisitIssues { get; private set; }=[];
    internal IReadOnlyDictionary<int,SpecialStructurePassage> PlannedStations { get; private set; }=new Dictionary<int,SpecialStructurePassage>();
    internal IReadOnlyDictionary<int,RoundaboutRouteRange> PlannedRoundabouts { get; private set; }=new Dictionary<int,RoundaboutRouteRange>();
    private const double TurnAngleDegrees = 45;
    private const double ForkAngleDegrees = 55;
    private const double MinimumForkSpreadDegrees = 5;
    private const double ExitOrderingToleranceDegrees = .5;
    private IReadOnlyList<RouteEdge>? indexedGraph;
    private Dictionary<ulong, RouteEdge[]> roadStarts = new();
    private Dictionary<(string Prefab, ulong Start), RouteEdge[][]> prefabStarts = new();
    private Dictionary<(string Prefab, ulong End), RouteEdge[]> prefabEnds = new();

    public NavigationManeuver? FindNext(IReadOnlyList<RouteEdge> route, double vehicleAlong,
        IReadOnlyList<RouteEdge> graph) => FindSequence(route, vehicleAlong, graph).FirstOrDefault();

    /// <summary>
    /// Known decisions in route order. An unsupported nearer choice truncates the
    /// sequence; already confirmed earlier decisions remain available to callers.
    /// </summary>
    public IReadOnlyList<NavigationManeuver> FindSequence(IReadOnlyList<RouteEdge> route, double vehicleAlong,
        IReadOnlyList<RouteEdge> graph) => FindSequence(route, vehicleAlong, graph, out _);

    /// <summary>
    /// Also reports the absolute route arc length verified before an unknown junction.
    /// Invalid or disconnected input confirms no distance.
    /// </summary>
    public IReadOnlyList<NavigationManeuver> FindSequence(IReadOnlyList<RouteEdge> route, double vehicleAlong,
        IReadOnlyList<RouteEdge> graph, out double confirmedUntil)
        => FindSequence(route, vehicleAlong, graph, out confirmedUntil, out _);

    public IReadOnlyList<NavigationManeuver> FindSequence(IReadOnlyList<RouteEdge> route, double vehicleAlong,
        IReadOnlyList<RouteEdge> graph, out double confirmedUntil, out bool hasUnresolvedJoin)
        => FindSequence(route, vehicleAlong, graph, out confirmedUntil, out hasUnresolvedJoin, out _);

    /// <summary>
    /// Unresolved join position is an absolute route distance, or infinity when none is ahead.
    /// Roundabout ranges must be ordered, disjoint visits of this exact route;
    /// their actions share the range's absolute start and end positions.
    /// </summary>
    public IReadOnlyList<NavigationManeuver> FindSequence(IReadOnlyList<RouteEdge> route, double vehicleAlong,
        IReadOnlyList<RouteEdge> graph, out double confirmedUntil, out bool hasUnresolvedJoin,
        out double firstUnresolvedJoinAlong,LaneNavigationPlan? selectedLanes=null,
        IReadOnlyList<RoundaboutRouteRange>? roundaboutRanges=null)
        =>FindSequence(route,vehicleAlong,graph,out confirmedUntil,out hasUnresolvedJoin,out firstUnresolvedJoinAlong,
            selectedLanes,roundaboutRanges,0,null,null,null);

    internal IReadOnlyList<NavigationManeuver> FindSequence(IReadOnlyList<RouteEdge> route,double vehicleAlong,
        IReadOnlyList<RouteEdge> graph,out double confirmedUntil,out bool hasUnresolvedJoin,out double firstUnresolvedJoinAlong,
        LaneNavigationPlan? selectedLanes,IReadOnlyList<RoundaboutRouteRange>? roundaboutRanges,int startVisit,
        IReadOnlySet<int>? recheckVisits,IReadOnlyDictionary<int,ConfirmedSilentMerge>? previousMerges,IReadOnlyList<double>? referenceStarts,bool stopAtMissing=false,
        IReadOnlyList<SpecialStructurePassage>? specialRanges=null,Func<int,ulong,MapQueryIssue?>? describeStationExit=null,
        Func<int,IReadOnlyList<LaneMergeObservation>>? planMerges=null,Action<int,NavigationManeuver>? actionConstructed=null)
    {
        confirmedUntil = referenceStarts?[startVisit]??0;
        hasUnresolvedJoin = false;
        firstUnresolvedJoinAlong = double.PositiveInfinity;
        var unresolvedSpans=new List<NavigationUnresolvedSpan>();UnresolvedSpans=unresolvedSpans;
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(graph);
        var result = new List<NavigationManeuver>();
        var visitActions=new List<(int,NavigationManeuver)>();VisitActions=visitActions;
        var visitUnresolved=new List<(int,NavigationUnresolvedSpan,bool)>();VisitUnresolved=visitUnresolved;
        var visitIssues=new List<(int,MapQueryIssue)>();VisitIssues=visitIssues;
        var plannedStations=new Dictionary<int,SpecialStructurePassage>();PlannedStations=plannedStations;
        var plannedRoundabouts=new Dictionary<int,RoundaboutRouteRange>();PlannedRoundabouts=plannedRoundabouts;
        var failures=new List<RoutePlanningDiagnostic>();VisitFailures=failures;
        var noActions = new Dictionary<int, JunctionNoActionReason>();
        JunctionNoActions = noActions;
        var forkIssues=new List<RoadForkDiagnostic>();ForkDiagnostics=forkIssues;
        var ranges=roundaboutRanges??[];
        ValidateRoundaboutRanges(route,ranges);
        var specials=specialRanges??[];
        bool InSpecialStructure(int visit)=>ranges.Any(r=>r.ContainsVisit(visit))||specials.Any(t=>t.ContainsVisit(visit));
        Components.ClearVisitResults();
        if (!double.IsFinite(vehicleAlong) || vehicleAlong < 0 || route.Count == 0) return result;
        for (int i = startVisit; i < route.Count; i++)
            if (!HasPassageGeometry(route[i]))
            {
                failures.Add(RoutePlanningDiagnostic.At(i,route[i],"The loaded route passage has no usable native geometry."));
                return result;
            }
        for (int i = Math.Max(1,startVisit); i < route.Count; i++)
            if (!Connected(route[i - 1], route[i]))
            {
                var previous=route[i-1];
                var next=route[i];
                failures.Add(RoutePlanningDiagnostic.At(i,next,
                    $"The loaded passages do not connect at the shared boundary: previous={previous.Id}, previous outlet={previous.EndNodeUid:X16}, next entrance={next.StartNodeUid:X16}."));
                return result;
            }
        referenceStarts??=RouteGeometry.Stations(route);
        Index(graph);
        var planComponent=Components.BeginRoute(route,graph,selectedLanes,MissingConnection,previousMerges,referenceStarts,stopAtMissing);

        if (route.Count == 1 && PrefabKey(route[0]) is null&&!InSpecialStructure(0))
        {
            if (PrefabKey(route[0]) is null) confirmedUntil = referenceStarts[1];
            return result;
        }
        int visit=startVisit;
        for (int i = startVisit; i < route.Count; i++)
        {
            visit=i;
            var current = route[i];
            if(recheckVisits is not null&&!recheckVisits.Contains(i))
            {
                confirmedUntil=referenceStarts[i+1];continue;
            }
            double offset=referenceStarts[i],end=referenceStarts[i+1];
            if(specials.FirstOrDefault(passage=>passage.Range.StartVisitIndex==i) is {} special)
            {
                special=special.Plan(route,describeStationExit,actionConstructed);
                plannedStations.Add(i,special);
                if(special.AwaitingExit)
                {
                    AddUnresolved(new(special.Range.StartMeters,special.Range.EndMeters){NeedsMapObjects=special.Issue is MissingMapObjects});
                    confirmedUntil=referenceStarts[^1];
                    break;
                }
                if(special.Action is {} action&&action.DistanceMeters>=vehicleAlong)
                    AddAction(action with
                    {
                        DistanceMeters=action.DistanceMeters-vehicleAlong,EntryDistanceMeters=action.EntryDistanceMeters-vehicleAlong,
                        EndDistanceMeters=action.EndDistanceMeters-vehicleAlong
                    },recordConstruction:false);
                confirmedUntil=special.Range.EndMeters;
                i=special.Range.EndVisitIndexExclusive-1;
                continue;
            }
            if(current.JunctionLaneComponent is not null)current=ResolveJunctionLaneComponent(route,i);
            if (ranges.FirstOrDefault(r=>r.StartVisitIndex==i) is {} ring)
            {
                if(ring.PlanPassage is {} planPassage)
                {
                    ring=planPassage();
                    ValidateRoundaboutRanges(route,[ring]);
                }
                plannedRoundabouts.Add(i,ring);
                if(ring.AwaitingExit)
                {
                    AddUnresolved(new(ring.StartMeters,ring.EndMeters){NeedsMapObjects=true});
                    confirmedUntil=referenceStarts[^1];
                    break;
                }
                foreach(var action in ring.Actions.Where(a=>a.DistanceMeters>=vehicleAlong).Select(a=>a with
                {DistanceMeters=a.DistanceMeters-vehicleAlong,EntryDistanceMeters=a.EntryDistanceMeters-vehicleAlong,EndDistanceMeters=a.EndDistanceMeters-vehicleAlong,
                    SpeechSequenceStartDistanceMeters=a.SpeechSequenceStartDistanceMeters-vehicleAlong}))AddAction(action,recordConstruction:false);
                confirmedUntil=ring.EndMeters;i=ring.EndVisitIndexExclusive-1;continue;
            }
            var laneMerges=current.JunctionLaneDependency is null&&current.LanePaths.Count>0?planMerges?.Invoke(i)??[]:[];
            if(laneMerges.Any(merge=>merge.Origin?.MapIssue is MissingMapObjects))
            {
                AddUnresolved(new(offset,end){NeedsMapObjects=true},ordinary:false);
                confirmedUntil=referenceStarts[^1];
                break;
            }
            int unresolvedCount=Components.VisitUnresolved.Count;
            int failureCount=Components.VisitFailures.Count;
            var actions=planComponent(i)??[];
            bool componentPending=Components.VisitUnresolved.Count>unresolvedCount;
            foreach(var (_,span) in Components.VisitUnresolved.Skip(unresolvedCount))
            {
                hasUnresolvedJoin=true;
                firstUnresolvedJoinAlong=Math.Min(firstUnresolvedJoinAlong,span.StartMeters);
                AddUnresolved(span,ordinary:false);
            }
            foreach(var failure in Components.VisitFailures.Skip(failureCount))
            {
                failures.Add(failure);
                if(failure.Fork is {} fork)forkIssues.Add(fork);
            }
            if (end >= vehicleAlong && current.JunctionLaneDependency is not null)
            {
                visitIssues.Add((i,current.JunctionLaneDependency));
                var merges=actions.Where(action=>action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage).ToArray();
                AddComponentActions(merges);
                double pendingAt=Math.Max(offset,merges.Select(merge=>merge.EndDistanceMeters).Max()??offset);
                AddUnresolved(new(pendingAt,Math.Max(pendingAt,end))
                    {NeedsMapObjects=current.JunctionLaneDependency is MissingMapObjects});
                if(current.JunctionLaneDependency is not MissingMapObjects)
                    failures.Add(RoutePlanningDiagnostic.At(i,current,current.JunctionLaneDependency.Reason));
                if(stopAtMissing){confirmedUntil=referenceStarts[^1];break;}
                confirmedUntil=end;continue;
            }
            if(!componentPending)
                AddComponentActions(LaneContractionGuidance.CreateActions(laneMerges));
            // A PPD can assign both ends of parallel, straight service lanes to
            // one SDK interface. A U-turn requires the permitted lanes to reverse.
            if(current.ReturnsToEntry&&current.LanePaths.Any(p=>p.CurveIndices.Count>0&&p.LengthMeters>.001
                &&p.EntryNodeUid==current.StartNodeUid&&p.ExitNodeUid==current.EndNodeUid))
            {
                if(end>=vehicleAlong && (current.LanePaths.MinBy(lane => lane.LengthMeters) is { } reference && ReversesHeading(reference)))
                    AddAction(new("return:"+current.Id,ManeuverKind.UTurn,offset-vehicleAlong,current.Id,current.Id)
                        {JunctionId="prefab:"+PrefabKey(current),EntryDistanceMeters=offset-vehicleAlong,EndDistanceMeters=end-vehicleAlong,
                            JunctionLaneInstruction=JunctionInstruction(current,ManeuverKind.UTurn),
                            UseJunctionOrdinal=current.Junction?.IsAnyJunction==true});
                else if (end >= vehicleAlong)
                    noActions[i] = JunctionNoActionReason.NativeReturnDoesNotReverseHeading;
                confirmedUntil=end;continue;
            }
            // Non-crossing components have one authority for roles, lane fate,
            // wording and action/lifetime anchors. Legacy lamps and auxiliary
            // timing must never override these structural results.
            if(PrefabKey(current) is not null&&current.Junction?.IsJunction!=true)
            {
                if(end>=vehicleAlong)AddComponentActions(actions);
                if(stopAtMissing&&componentPending)
                {confirmedUntil=referenceStarts[^1];break;}
                confirmedUntil=end;continue;
            }
            // A road is known up to its exit even if the choice beyond it is unknown.
            // A prefab requires its connection to be validated before advancing.
            if (PrefabKey(current) is null) confirmedUntil = end;
            if (PrefabKey(current) is { } prefab && end >= vehicleAlong)
            {
                var connections = prefabStarts.GetValueOrDefault((prefab, current.StartNodeUid)) ?? [];
                string? laneSelection = current.JunctionLanes?.Instruction(current.JunctionLaneExit??current.EndNodeUid);
                var previous = i > 0 ? route[i - 1] : null;
                var following = i + 1 < route.Count ? route[i + 1] : null;
                bool rampJunction=current.Junction?.IsRampPassage(connections.Length)==true;
                bool anyJunction=current.Junction?.IsJunction==true||rampJunction;
                if (offset < vehicleAlong)
                {
                    if ((prefabEnds.GetValueOrDefault((prefab, current.EndNodeUid)) ?? [])
                        .Any(e => e.StartNodeUid != current.StartNodeUid))
                    {
                        var decision = RoadJoinClassifier.Classify(current);
                        var role = decision.Role;
                        if (role == RoadJoinRole.Entering || role == RoadJoinRole.Ambiguous
                            && (!HasNativePassage(current) || current.JoinPriorityDependency is not null))
                        {
                            hasUnresolvedJoin = true; firstUnresolvedJoinAlong = Math.Min(firstUnresolvedJoinAlong, offset);
                            if(current.JoinPriorityDependency is {} dependency)visitIssues.Add((i,dependency));
                            if(current.JoinPriorityDependency is MissingMapObjects)AddUnresolved(new(offset,end){NeedsMapObjects=true});
                            else ForkFailure(current,offset,end,current.JoinPriorityDependency?.Reason??decision.Reason
                                ?? $"Converging passages could not establish the selected entrance's merge role ({role}).");
                        }
                    }
                    noActions[i] = JunctionNoActionReason.AlreadyEntered;
                    confirmedUntil = end;  continue;
                }
                if (!connections.Any(g => g[0].EndNodeUid == current.EndNodeUid))
                {
                    failures.Add(RoutePlanningDiagnostic.At(i,current,"The selected outlet is absent from the current native graph."));
                    AddUnresolved(new(offset,end));
                    return result;
                }
                if (connections.Length == 1)
                {
                    if (laneSelection is not null)
                    {
                        var direction = NativeTangent(current, true) is {} laneEntry && NativeTangent(current, false) is {} laneExit
                            ? LaneSelectionDirection(Angle(laneEntry, laneExit)) : (ManeuverKind?)null;
                        var kind = direction == ManeuverKind.Straight ? ManeuverKind.ChooseLanes : direction;
                        AddAction(new($"prefab:{prefab}:{current.StartNodeUid:X16}:{current.EndNodeUid:X16}", kind ?? ManeuverKind.ChooseLanes,
                            offset - vehicleAlong, previous?.Id ?? current.Id, following?.Id ?? current.Id)
                        {
                            EntryDistanceMeters = offset - vehicleAlong, EndDistanceMeters = end - vehicleAlong,
                            JunctionId = "prefab:" + prefab, UseJunctionOrdinal = kind.HasValue && kind != ManeuverKind.ChooseLanes,
                            Instruction = direction is null ? "请" + laneSelection
                                : kind == ManeuverKind.ChooseLanes ? NavigationPrompts.Action(direction.Value) : null,
                            JunctionLaneInstruction = direction is null ? "请" + laneSelection
                                : NavigationPrompts.Action(direction.Value) + "，" + laneSelection,
                            HasSeparateApproachRoad = previous is not null && PrefabKey(previous) is null
                        });
                        confirmedUntil = end;

                        continue;
                    }
                    // Native shared curves prove an immediate side-road join even
                    // when the through entrance also has another legal outlet.
                    var direct=DirectJunctionJoin.Find(current,prefabEnds.GetValueOrDefault((prefab,current.EndNodeUid))??[]);
                    if(direct is not null&&NativeTangent(current,true) is {} directEntry
                        &&NativeTangent(current,false) is {} directExit)
                    {
                        double angle=Angle(directEntry,directExit);
                        var kind=Math.Abs(angle)>=150?ManeuverKind.UTurn:
                            angle<=-TurnAngleDegrees?ManeuverKind.TurnLeft:angle>=TurnAngleDegrees?ManeuverKind.TurnRight:
                            angle<0?ManeuverKind.KeepLeft:angle>0?ManeuverKind.KeepRight:ManeuverKind.Straight;
                        string? warning=direct.TrafficSide switch{NavigationSide.Left=>"注意左侧来车",NavigationSide.Right=>"注意右侧来车",_=>null};
                        if(warning is null)forkIssues.Add(new(prefab,current.StartNodeUid,current.EndNodeUid,"Direct merge confirmed; the side of approaching main-road traffic is ambiguous"));
                        AddAction(new($"direct-join:{prefab}:{current.StartNodeUid:X16}:{current.EndNodeUid:X16}",kind,
                            offset-vehicleAlong,i>0?route[i-1].Id:current.Id,current.Id)
                        {EntryDistanceMeters=offset-vehicleAlong,EndDistanceMeters=end-vehicleAlong,JunctionId="prefab:"+prefab,
                            ExecutionInstruction=warning is null?null:NavigationPrompts.Action(kind)+"，"+warning,
                            HasSeparateApproachRoad=i>0&&PrefabKey(route[i-1]) is null});
                        confirmedUntil=end;continue;
                    }
                    var merge = MergeDecision(current, prefab);
                    if (merge.Failure is not null && HasNativePassage(current) && current.JoinPriorityDependency is null)
                    {
                        // A priority tie at a confluence does not create another
                        // route choice. All approach lanes reach this sole outlet.
                        if (NativeTangent(current, true) is not { } entry || NativeTangent(current, false) is not { } exit)
                        {
                            UnresolvedDirection(current,offset,end);
                            return result;
                        }
                        var direction = LaneSelectionDirection(Angle(entry, exit));
                        if (direction == ManeuverKind.Straight)
                            noActions[i] = JunctionNoActionReason.SoleOutletFollowsNativeLanes;
                        else
                            AddAction(new($"prefab:{prefab}:{current.StartNodeUid:X16}:{current.EndNodeUid:X16}", direction,
                                offset - vehicleAlong, previous?.Id ?? current.Id, following?.Id ?? current.Id)
                            {
                                EntryDistanceMeters = offset - vehicleAlong,
                                EndDistanceMeters = end - vehicleAlong,
                                JunctionId = "prefab:" + prefab,
                                UseJunctionOrdinal = true,
                                HasSeparateApproachRoad = previous is not null && PrefabKey(previous) is null
                            });
                        confirmedUntil = end;

                        continue;
                    }
                    if (merge.Failure is not null)
                    {
                        hasUnresolvedJoin=true;
                        firstUnresolvedJoinAlong=Math.Min(firstUnresolvedJoinAlong,offset);
                        if(current.JoinPriorityDependency is {} dependency)visitIssues.Add((i,dependency));
                        if(current.JoinPriorityDependency is MissingMapObjects)AddUnresolved(new(offset,end){NeedsMapObjects=true});
                        else ForkFailure(current,offset,end,current.JoinPriorityDependency?.Reason??merge.Failure);
                        if(stopAtMissing){confirmedUntil=referenceStarts[^1];break;}
                    }
                    if (merge.Kind is { } mergeKind)
                    {
                        AddAction(new($"merge:{prefab}:{current.StartNodeUid:X16}:{current.EndNodeUid:X16}",
                            mergeKind, offset - vehicleAlong, i > 0 ? route[i - 1].Id : current.Id,
                            i + 1 < route.Count ? route[i + 1].Id : current.Id)
                        { EntryDistanceMeters = offset - vehicleAlong, EndDistanceMeters = end - vehicleAlong, JunctionId = "prefab:" + prefab,
                            JunctionKind=rampJunction?NavigationJunctionKind.Ramp:NavigationJunctionKind.Ordinary,
                            HasSeparateApproachRoad = i > 0 && PrefabKey(route[i - 1]) is null });
                    }
                    else if(merge.Failure is null&&anyJunction)
                        AddAction(new($"prefab:{prefab}:{current.StartNodeUid:X16}:{current.EndNodeUid:X16}",ManeuverKind.Straight,
                            offset-vehicleAlong,i>0?route[i-1].Id:current.Id,i+1<route.Count?route[i+1].Id:current.Id)
                        {EntryDistanceMeters=offset-vehicleAlong,EndDistanceMeters=end-vehicleAlong,JunctionId="prefab:"+prefab,
                            JunctionKind=rampJunction?NavigationJunctionKind.Ramp:NavigationJunctionKind.Ordinary,
                            IsMinorStraight=current.Junction?.IsJunction==true&&current.IsMinorStraight,IsMainRoadContinuation=true,
                            StraightExitSides=AlternativeExitSides(current,connections),
                            HasSeparateApproachRoad=i>0&&PrefabKey(route[i-1]) is null});
                }
                // All angle-based maneuvers share this junction-only rule.
                if (connections.Length >= 2 && current.Junction?.IsJunction == true)
                {
                    var entry = NativeTangent(current, true);
                    var chosen = NativeTangent(current, false);
                    var exits = entry.HasValue && chosen.HasValue
                        ? JunctionExitDirections(current, connections, previous, following) : null;
                    bool mainContinuation = false;
                    ManeuverKind? actionDirection = exits is null ? null : ClassifyJunctionAngles(entry!.Value,
                        chosen!.Value, exits, previous?.RoadType, current.EndNodeUid, out mainContinuation);
                    if (actionDirection is null && (laneSelection is not null || exits is null && HasNativePassage(current)))
                    {
                        if (!entry.HasValue || !chosen.HasValue)
                        {
                            UnresolvedDirection(current,offset,end);
                            return result;
                        }
                        actionDirection = LaneSelectionDirection(Angle(entry.Value, chosen.Value));
                    }
                    if (actionDirection is null)
                    {
                        if (exits is null)
                        {
                            ForkFailure(current,offset,end,"The junction's native outlet directions cannot establish the selected fork.");
                            return result;
                        }
                        noActions[i] = JunctionNoActionReason.SoleForwardOutlet;
                    }
                    if (actionDirection is { } kind)
                    {
                        bool chooseForStraight=laneSelection is not null&&kind==ManeuverKind.Straight;
                        AddAction(new($"prefab:{prefab}:{current.StartNodeUid:X16}:{current.EndNodeUid:X16}",
                            chooseForStraight?ManeuverKind.ChooseLanes:kind, offset - vehicleAlong, previous?.Id ?? current.Id, following?.Id ?? current.Id)
                        {
                            EntryDistanceMeters = offset - vehicleAlong, EndDistanceMeters = end - vehicleAlong,
                            JunctionId = "prefab:" + prefab,
                            UseJunctionOrdinal = !chooseForStraight && kind != ManeuverKind.Straight,
                            HasSeparateApproachRoad = previous is not null && PrefabKey(previous) is null,
                            Instruction=chooseForStraight?NavigationPrompts.Action(kind):null,
                            JunctionLaneInstruction=laneSelection is null?null:NavigationPrompts.Action(kind)+"，"+laneSelection,
                            IsMainRoadContinuation = mainContinuation&&!chooseForStraight,
                            IsMinorStraight=kind==ManeuverKind.Straight&&!chooseForStraight&&current.IsMinorStraight,
                            StraightExitSides=exits is null ? NavigationSide.None
                                : AlternativeExitSides(entry!.Value, chosen!.Value, current.EndNodeUid, exits.Select(e=>(e.End,e.Direction)))
                        });
                    }
                }
            }
            else if (PrefabKey(current) is null && i + 1 < route.Count
                && PrefabKey(route[i + 1]) is null && !InSpecialStructure(i+1) && end >= vehicleAlong)
            {
                // Ordinary road joins still validate continuity, but are not junction rules.
                var exits = (roadStarts.GetValueOrDefault(current.EndNodeUid) ?? [])
                    .Where(e => e.Id != current.Id && e.EndNodeUid != current.StartNodeUid).ToArray();
                if (!exits.Any(e => SameEdge(e, route[i + 1]))
                    || exits.Length >= 2 && exits.Any(e => !HasPassageGeometry(e) || !Connected(current, e)))
                {
                    var next=route[i+1];
                    string reason=!exits.Any(e=>SameEdge(e,next))?"The selected road connection is absent from the loaded native outlets."
                        :"A loaded road outlet has unusable geometry or does not connect at the junction.";
                    failures.Add(RoutePlanningDiagnostic.At(i,next,reason));
                    AddUnresolved(new(end,referenceStarts[i+2]));
                    confirmedUntil=end;
                    return result;
                }
            }
            confirmedUntil = end;

        }
        return result.OrderBy(a=>a.DistanceMeters).ToArray();

        void UnresolvedDirection(RouteEdge edge,double start,double end)
        {
            var issue=MissingJunctionDirection(edge);
            if(!stopAtMissing)throw issue;
            failures.Add(RoutePlanningDiagnostic.At(visit,edge,issue.Message));
            AddUnresolved(new(start,end));
        }

        void ForkFailure(RouteEdge edge,double start,double end,string reason)
        {
            var diagnostic=new RoadForkDiagnostic(PrefabKey(edge)!,edge.StartNodeUid,edge.EndNodeUid,reason);
            forkIssues.Add(diagnostic);
            failures.Add(RoutePlanningDiagnostic.At(visit,edge,diagnostic.Reason,diagnostic));
            AddUnresolved(new(start,end));
        }

        void AddUnresolved(NavigationUnresolvedSpan span,bool ordinary=true)
        {
            unresolvedSpans.Add(span);
            visitUnresolved.Add((visit,span,ordinary));
        }

        void AddAction(NavigationManeuver action,bool recordConstruction=true)
        {
            result.Add(action);
            visitActions.Add((visit,action));
            if(recordConstruction)actionConstructed?.Invoke(visit,action);
        }

        void AddComponentActions(IEnumerable<NavigationManeuver> actions)
        {
            foreach(var action in actions)
                AddAction(vehicleAlong==0?action:action with{DistanceMeters=action.DistanceMeters-vehicleAlong,
                    EntryDistanceMeters=action.EntryDistanceMeters-vehicleAlong,EndDistanceMeters=action.EndDistanceMeters-vehicleAlong,
                    SpeechSequenceStartDistanceMeters=action.SpeechSequenceStartDistanceMeters-vehicleAlong});
        }
    }

    private List<(ulong End, Vector2 Direction, string? RoadType)>? JunctionExitDirections(RouteEdge current,
        RouteEdge[][] connections, RouteEdge? previous, RouteEdge? following)
    {
        var exits = new List<(ulong End, Vector2 Direction, string? RoadType)>();
        foreach (var group in connections)
        {
            ulong exit = group[0].EndNodeUid;
            var valid = group.Where(HasPassageGeometry).Where(NativeGeometrySupported).ToArray();
            if (valid.Length == 0) return null;
            Vector2? direction;
            string? roadType = null;
            if (exit == current.EndNodeUid)
            {
                direction = NativeTangent(current, false);
                roadType = following?.RoadType;
            }
            else
            {
                var outside = (roadStarts.GetValueOrDefault(exit) ?? []).Where(edge => previous is null || edge.Id != previous.Id)
                    .DistinctBy(edge => (edge.Id, edge.StartNodeUid, edge.EndNodeUid)).ToArray();
                if (outside.Length > 1) return null;
                if (outside.Length == 1)
                {
                    if (!HasPassageGeometry(outside[0]) || !valid.Any(edge => Connected(edge, outside[0]))) return null;
                    roadType = outside[0].RoadType;
                }
                var headings = valid.Select(edge => NativeTangent(edge, false)).ToArray();
                direction = headings[0];
                if (!direction.HasValue || headings.Any(heading => !heading.HasValue
                    || Vector2.Dot(direction.Value, heading.Value) < .98f)) return null;
            }
            if (direction is null) return null;
            exits.Add((exit, direction.Value, roadType));
        }
        return exits;
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private static void ValidateRoundaboutRanges(IReadOnlyList<RouteEdge> route,IReadOnlyList<RoundaboutRouteRange> ranges)
    {
        int previousEnd=0;
        foreach(var range in ranges)
        {
            if(range.StartVisitIndex<previousEnd||range.EndVisitIndexExclusive<=range.StartVisitIndex||range.EndVisitIndexExclusive>route.Count
                ||!double.IsFinite(range.StartMeters)||!double.IsFinite(range.EndMeters)||range.EndMeters<=range.StartMeters
                ||(range.Actions.Count==0&&range.PlanPassage is null&&!range.AwaitingExit&&!(range.StartsInside&&range.EndsInside))||range.Actions.Any(a=>a.DistanceMeters<range.StartMeters||a.DistanceMeters>range.EndMeters
                    ||!double.IsFinite(a.DistanceMeters)||a.EndDistanceMeters!=range.EndMeters||a.SpeechSequenceStartDistanceMeters!=range.StartMeters))
                throw new NavigationContractException($"Roundabout {range.RingId}: visit range or actions do not match the original route contract.");
            previousEnd=range.EndVisitIndexExclusive;
        }
    }

    private void Index(IReadOnlyList<RouteEdge> graph)
    {
        if (ReferenceEquals(indexedGraph, graph)) return;
        var edges = graph.Where(e => e is not null && !string.IsNullOrEmpty(e.Id)&&!e.ReturnsToEntry).ToArray();
        roadStarts = edges.Where(e => PrefabKey(e) is null).GroupBy(e => e.StartNodeUid)
            .ToDictionary(g => g.Key, g => g.ToArray());
        prefabStarts = edges.Where(e => PrefabKey(e) is not null)
            .GroupBy(e => (Prefab: PrefabKey(e)!, Start: e.StartNodeUid))
            .ToDictionary(g => g.Key, g => g.Where(e => e.EndNodeUid != e.StartNodeUid)
                .GroupBy(e => e.EndNodeUid).Select(x => x.ToArray()).ToArray());
        prefabEnds = edges.Where(e => PrefabKey(e) is not null)
            .GroupBy(e => (Prefab: PrefabKey(e)!, End: e.EndNodeUid))
            .ToDictionary(g => g.Key, g => g.ToArray());
        indexedGraph = graph;
    }

    internal static RouteEdge ResolveJunctionLaneComponent(IReadOnlyList<RouteEdge> route,int index)
    {
        var edge=route[index];
        var component=edge.JunctionLaneComponent;
        if(component?.InternalNodes is not {} internalNodes)return edge;
        var objects=component.Layouts.Values.First().V3!.Objects;
        int first=index;
        while(first>0&&internalNodes.Contains(route[first].StartNodeUid)&&Member(route[first-1]))first--;
        int last=index;
        while(last+1<route.Count&&internalNodes.Contains(route[last].EndNodeUid)&&Member(route[last+1]))last++;
        ulong exit=route[last].EndNodeUid;
        if(internalNodes.Contains(exit))return edge; // the SDK prefix ends inside the component
        var entry=route[first];
        if(ulong.TryParse(PrefabKey(entry),System.Globalization.NumberStyles.HexNumber,null,out ulong owner)
            &&component.Layouts.TryGetValue(new(owner,entry.StartNodeUid),out var layout))
        {
            _=layout.Instruction(exit); // a proven approach and outlet must be represented
            return edge with{JunctionLanes=layout,JunctionLaneExit=exit};
        }
        // SDK clipping may remove the entry. Only a concordant instruction is
        // determined from that partial route.
        var eligible=component.Layouts.Values.Where(candidate=>candidate.Lanes.Any(lane=>lane.Exits.Contains(exit))).ToArray();
        if(internalNodes.Contains(entry.StartNodeUid)&&eligible.Length>0
            &&!component.Diagnostics.Any(diagnostic=>diagnostic.Contract=="first-legal-cross-section")
            &&eligible.Select(candidate=>candidate.Instruction(exit)).Distinct().Count()==1)
            return edge with{JunctionLanes=eligible[0],JunctionLaneExit=exit};
        return edge;

        bool Member(RouteEdge candidate)
            =>ulong.TryParse(PrefabKey(candidate),System.Globalization.NumberStyles.HexNumber,null,out ulong id)&&objects.Contains(id);
    }

    private static string? JunctionInstruction(RouteEdge passage, ManeuverKind direction)
        => passage.JunctionLanes?.Instruction(passage.JunctionLaneExit??passage.EndNodeUid) is { } lanes
            ? NavigationPrompts.Action(direction) + "，" + lanes
            : null;

    private static bool HasNativePassage(RouteEdge passage)
        => passage.LanePaths.Count > 0 && passage.LanePaths.All(path => path.NativeGeometry is not null
            && path.EntryNodeUid == passage.StartNodeUid && path.ExitNodeUid == passage.EndNodeUid && path.CurveIndices.Count > 0);

    private static NavigationContractException MissingJunctionDirection(RouteEdge passage)
        => new($"{passage.JunctionLanes?.MapContext}, {passage.Id}, "
            + $"approach {passage.StartNodeUid:X16}, exit {passage.EndNodeUid:X16}, "
            + $"boundaries [{passage.JunctionLanes?.BoundaryEvidence}]: the junction choice requires a native direction.");

    private static ManeuverKind LaneSelectionDirection(double angle) => angle switch
    {
        <= -150 or >= 150 => ManeuverKind.UTurn,
        <= -TurnAngleDegrees => ManeuverKind.TurnLeft,
        >= TurnAngleDegrees => ManeuverKind.TurnRight,
        _ => ManeuverKind.Straight
    };

    private (ManeuverKind? Kind, string? Failure) MergeDecision(RouteEdge selected, string prefab)
    {
        var alternatives = (prefabEnds.GetValueOrDefault((prefab, selected.EndNodeUid)) ?? [])
            .Where(e => e.StartNodeUid != selected.StartNodeUid).ToArray();
        if (alternatives.Length == 0) return (null, null);
        var decision = RoadJoinClassifier.Classify(selected);
        if (decision.Role == RoadJoinRole.Ambiguous) return (null, decision.Reason??"Converging passages do not establish merge priority.");
        if (decision.Role != RoadJoinRole.Entering) return (null, null);
        // Independent side lanes are not yet a required lane change. Their full
        // approach is handled only once a later merge or mandatory main-road exit
        // constraint proves that the added lane must be left.
        if(RoadJoinTopology.IndependentEntries(selected.LaneConnections,selected.EndNodeUid).Count>0)return(null,null);
        var main = alternatives.FirstOrDefault(e => e.StartNodeUid == decision.MainEntry);
        if (main is null || main.Points.Count < 4 || selected.Points.Count < 4
            || NativeTangent(main, false) is not { } direction) return (null, "Merge priority is known, but the main or entering lane lacks usable geometry.");
        // Geometry only labels left/right after lane structure establishes a road merge.
        var delta = selected.Points[LastLanePoint(selected)] - main.Points[LastLanePoint(main)];
        double side = direction.X * delta.Z - direction.Y * delta.X;
        if (Math.Abs(side) < .1)
        {
            delta = selected.Points[FirstLanePoint(selected)] - main.Points[FirstLanePoint(main)];
            side = direction.X * delta.Z - direction.Y * delta.X;
        }
        if (Math.Abs(side) < .1) return (null, "Merge priority is known, but the native lanes do not establish the side of the merge.");
        return (side > 0 ? ManeuverKind.MergeLeft : ManeuverKind.MergeRight, null);
    }

    /// <summary>Junction rule: classify all turns, reversals and shallow directions together.
    /// Called only for prefabs confirmed to contain crossing movements.</summary>
    private static ManeuverKind? ClassifyJunctionAngles(Vector2 entry, Vector2 selected,
        IReadOnlyList<(ulong End, Vector2 Direction, string? RoadType)> exits,
        string? entryType, ulong selectedEnd, out bool mainContinuation)
    {
        mainContinuation = false;
        if (exits.Select(e => e.End).Distinct().Count() < 2) return null;
        var choices = exits.Select(e => (e.End, Angle: Angle(entry, e.Direction), e.RoadType)).ToList();
        double chosen = Angle(entry, selected);
        if (Math.Abs(chosen) >= 150) return ManeuverKind.UTurn;
        choices.RemoveAll(c => Math.Abs(c.Angle) >= 150);
        if (choices.Select(c => c.End).Distinct().Count() < 2) return null;
        var angles = choices.Select(c => c.Angle).ToArray();
        if (chosen <= -TurnAngleDegrees) return ManeuverKind.TurnLeft;
        if (chosen >= TurnAngleDegrees) return ManeuverKind.TurnRight;
        if (angles.All(a => Math.Abs(a) <= ForkAngleDegrees) && angles.Max() - angles.Min() >= MinimumForkSpreadDegrees)
        {
            // A unique road-type continuation takes precedence over a nearly straight
            // ramp. Otherwise geometry can still identify an unambiguous straight exit.
            bool typed = !string.IsNullOrWhiteSpace(entryType)
                && choices.All(c => !string.IsNullOrWhiteSpace(c.RoadType));
            ulong? mainEnd = null;
            if (typed)
            {
                var matching = choices.Where(c => c.RoadType == entryType).ToArray();
                if (matching.Length == 1 && Math.Abs(matching[0].Angle) < TurnAngleDegrees
                    && choices.Any(c => c.RoadType != entryType)) mainEnd = matching[0].End;
            }
            if (mainEnd is null)
            {
                var straight = choices.Where(c => Math.Abs(c.Angle) <= 5).ToArray();
                if (straight.Length == 1 && choices.Where(c => c.End != straight[0].End)
                    .All(c => Math.Abs(c.Angle) - Math.Abs(straight[0].Angle) >= 5))
                    mainEnd = straight[0].End;
            }
            if (mainEnd == selectedEnd)
            {
                mainContinuation = true;
                return ManeuverKind.Straight;
            }
            bool left = angles.Any(a => a < chosen - ExitOrderingToleranceDegrees);
            bool right = angles.Any(a => a > chosen + ExitOrderingToleranceDegrees);
            if (!left && right) return ManeuverKind.KeepLeft;
            if (left && !right) return ManeuverKind.KeepRight;
        }
        return ManeuverKind.Straight;
    }

    private static double Angle(Vector2 incoming, Vector2 outgoing)
        => Math.Atan2(incoming.X * outgoing.Y - incoming.Y * outgoing.X,
            Vector2.Dot(incoming, outgoing)) * 180 / Math.PI;

    internal static NavigationSide AlternativeExitSides(RouteEdge selected,RouteEdge[][] connections)
    {
        NavigationSide sides=NavigationSide.None;
        // Fork branches already contain permitted entrance-to-exit lane paths and
        // native signals; never count a port that is only an opposing entrance.
        if(selected.ForkInfo is {} fork)
        {
            foreach(var branch in fork.Branches.Where(b=>b.ExitNode!=selected.EndNodeUid&&b.EntryOrders.Count>0
                &&connections.Any(g=>g[0].EndNodeUid==b.ExitNode&&g.Any(HasPassageGeometry))))
                sides|=branch.Signal switch{ForkSignal.Left=>NavigationSide.Left,ForkSignal.Right=>NavigationSide.Right,_=>NavigationSide.None};
            return sides;
        }
        if(NativeTangent(selected,true) is not {} entry||NativeTangent(selected,false) is not {} continuation)return sides;
        var outlets=connections.Where(g=>g[0].EndNodeUid!=selected.EndNodeUid)
            .SelectMany(g=>g.Where(HasPassageGeometry).Where(NativeGeometrySupported))
            .Select(e=>(e.EndNodeUid,Direction:NativeTangent(e,false))).Where(e=>e.Direction is not null)
            .Select(e=>(e.EndNodeUid,e.Direction!.Value));
        return sides|AlternativeExitSides(entry,continuation,selected.EndNodeUid,outlets);
    }

    private static NavigationSide AlternativeExitSides(Vector2 entry,Vector2 continuation,ulong selectedExit,
        IEnumerable<(ulong End,Vector2 Direction)> exits)
    {
        NavigationSide sides=NavigationSide.None;
        foreach(var exit in exits.Where(e=>e.End!=selectedExit))
        {
            // Keep the junction rule's existing U-turn exclusion and outlet-order
            // tolerance. No additional turn classification threshold is introduced.
            if(Math.Abs(Angle(entry,exit.Direction))>=150)continue;
            double relative=Angle(continuation,exit.Direction);
            if(relative < -ExitOrderingToleranceDegrees)sides|=NavigationSide.Left;
            if(relative > ExitOrderingToleranceDegrees)sides|=NavigationSide.Right;
        }
        return sides;
    }

    private static bool NativeGeometrySupported(RouteEdge edge)
        => edge.Points.Count < 4 || NativeTangent(edge, true).HasValue && NativeTangent(edge, false).HasValue;

    private static bool ReversesHeading(PrefabLanePath lane)
    {
        if(lane.CurveIndices.Count==0 || lane.Points.Count<2)return false;
        Vector3 entry,exit;
        if(lane.NativeGeometry is {} geometry)
        {
            if(geometry.Curves.FirstOrDefault(c=>c.Index==lane.CurveIndices[0]) is not {} first
                ||geometry.Curves.FirstOrDefault(c=>c.Index==lane.CurveIndices[^1]) is not {} last)return false;
            entry=first.StartTangent;exit=last.EndTangent;
        }
        else
        {
            var path=new LanePolyline(lane.Points, lane.SegmentStarts);
            entry=path.Heading(0);exit=path.Heading(path.Length);
        }
        var a=new Vector2(entry.X,entry.Z);var b=new Vector2(exit.X,exit.Z);
        return a.LengthSquared()>.000001f && b.LengthSquared()>.000001f && Math.Abs(Angle(a,b))>=150;
    }

    private static Vector2? NativeTangent(RouteEdge prefab, bool fromStart)
    {
        var native = fromStart ? prefab.NativeEntryTangent : prefab.NativeExitTangent;
        if (native is { } value)
        {
            var horizontal = new Vector2(value.X,value.Z);
            return float.IsFinite(horizontal.X)&&float.IsFinite(horizontal.Y)&&horizontal.LengthSquared()> .000001f
                ? Vector2.Normalize(horizontal) : null;
        }
        // Legacy/synthetic paths can still derive direction from their own geometry.
        // Never sample an adjacent road to infer a prefab's direction.
        if (prefab.Points.Count < 4) return Tangent(prefab,fromStart);
        int start = fromStart ? FirstLanePoint(prefab) : LastLanePoint(prefab);
        int end = fromStart ? LastLanePoint(prefab) : FirstLanePoint(prefab);
        int step = fromStart ? 1 : -1;
        for (int i = start; i != end; i += step)
        {
            var delta = fromStart ? prefab.Points[i + step] - prefab.Points[i]
                : prefab.Points[i] - prefab.Points[i + step];
            var horizontal = new Vector2(delta.X, delta.Z);
            if (horizontal.LengthSquared() > .000001f) return Vector2.Normalize(horizontal);
        }
        return null;
    }

    // Legacy representative polylines include a control center at each end.
    private static int FirstLanePoint(RouteEdge road)=>road.ControlPositions.HasValue?0:1;
    private static int LastLanePoint(RouteEdge road)=>road.Points.Count-1-FirstLanePoint(road);

    private static Vector2? Tangent(RouteEdge road, bool fromStart)
    {
        var origin = fromStart ? road.Points[0] : road.Points[^1];
        double length = 0;
        var previous = origin;
        Vector3 target = origin;
        for (int step = 1; step < road.Points.Count; step++)
        {
            target = road.Points[fromStart ? step : road.Points.Count - 1 - step];
            length += Vector3.Distance(previous, target);
            previous = target;
            if (length >= 20) break;
        }
        var delta = fromStart ? target - origin : origin - target;
        var horizontal = new Vector2(delta.X, delta.Z);
        return horizontal.LengthSquared() > .000001f ? Vector2.Normalize(horizontal) : null;
    }

    private static bool SameEdge(RouteEdge first, RouteEdge second)
        => first.Id == second.Id && first.StartNodeUid == second.StartNodeUid && first.EndNodeUid == second.EndNodeUid;

    private static bool Connected(RouteEdge first, RouteEdge second)
        => first.EndNodeUid == second.StartNodeUid;

    private static string? PrefabKey(RouteEdge road)
    {
        if (!road.Id.StartsWith("prefab:", StringComparison.Ordinal)) return null;
        var parts = road.Id.Split(':');
        return parts.Length == 4 && parts[1].Length != 0 ? parts[1] : null;
    }

    internal static bool HasPassageGeometry(RouteEdge road)
        => road is not null && !string.IsNullOrWhiteSpace(road.Id)
            && road.StartNodeUid != 0 && road.EndNodeUid != 0 && road.Points is { Count: >= 2 }
            && road.Points.All(p => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
            && Length(road) > .001;

    private static double Length(RouteEdge road)
        => RouteGeometry.Length(road);
}
