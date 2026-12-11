using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

public sealed record NavigationDiagnostic(string State, NavigationManeuver? Next = null, string? LastSpoken = null)
{
    internal string DiagnosticState { get; init; } = "No navigation status available.";
    public IReadOnlyList<LaneMergeObservation> LaneMerges { get; init; } = [];
    public IReadOnlyList<RoadForkDiagnostic> RoadForks { get; init; } = [];
    public IReadOnlyList<LaneRouteSection>? ReferenceLanes { get; init; }
    public IReadOnlyList<NavigationManeuver> Upcoming { get; init; } = [];
    public double? ConfirmedAheadMeters { get; init; }
    public bool DeferredUntilJunctionExit { get; init; }
}

/// <summary>Collects route events for the shared coordinator. Standalone callers only prepare and inspect due text; they never play audio.</summary>
public sealed class NavigationRuntime(SpeechPreparationCache? speech = null,
    Action<string>? log = null,GuidanceCoordinator? guidance=null, WarningPipeline? warnings=null) : IDisposable
{
    private readonly WarningPipeline cameraWarnings = warnings ?? new(guidance: guidance);
    private readonly Dictionary<int,(RouteComponent Source,RouteReferenceStructure Reference)> references=[];
    private sealed record ReferenceEntry(RouteEdge Source,RouteEdge? Camera,RouteEdge Reference);
    private readonly Dictionary<NativeRoadKey,ReferenceEntry> referenceEdges=[];
    private NavigationStructureEvidence? windowEvidence;
    private readonly RouteProgressTracker unavoidableProgress = new();
    private readonly SdkPassageIdentity sdkPassages = new();
    private string? cameraSession;
    private long routePlanVersion;
    private Dictionary<NativeRoadKey, long> unavoidableVisits = [];
    private RouteReferenceStructure? unavoidableReference;
    private double unavoidableOrigin;
    private long nextUnavoidableVisit;
    private RouteReferenceProjection? projection;
    private double referenceOriginAlongMeters;
    private string? cameraCoordinateFrame;
    internal int RouteLocationCount { get; private set; }
    internal int ReferenceProjectionCount { get; private set; }
    internal int CameraStructureBuildCount => cameraWarnings.StructureBuildCount;
    internal CameraRouteQuery? CameraQuery => cameraWarnings.CurrentQuery;
    internal RouteReferenceProjection? ReferenceProjection => projection;
    private readonly NavigationStructurePlanner structurePlanner = new(log);
    private readonly HashSet<SdkTransportPassage> transportPassages=[];
    private RouteSnapshot? transportRoute;
    private FerryJourneyIndex? transportIndex;
    private readonly Dictionary<int,(NavigationStructurePlan Plan,NavigationStructureEvidence Evidence)> structures=[];
    internal IReadOnlyList<int> RebuiltManeuverVisits { get; private set; }=[];
    private NavigationStructurePlan? publishedStructure;
    private long publishedGeneration=-1;
    private NavigationMapIdentity? mapIdentity;
    internal IReadOnlyList<int> CheckedSdkPassages=>paths?.CheckedSdkPassages??[];
    internal int ReferenceBuildCount { get; private set; }
    private readonly List<int> rebuiltReferences=[];
    internal IReadOnlyList<int> RebuiltReferenceVisits=>rebuiltReferences;
    private long structureFirstNodeOrdinal;
        public int StructureBuildCount { get; private set; }
    public int EventPlanBuildCount { get; private set; }
    internal IReadOnlyList<string> RebuiltSpeechActionIds { get; private set; }=[];
    /// <summary>Reword future named events without resetting progress or consumed triggers.</summary>
    internal GuidanceCoordinator Coordinator { get; } = guidance ?? GuidanceCoordinator.ForAnalysis(speech);
    private string? planningSession;
    private readonly NavigationEventPlanner eventPlanner=new();
    private double? speechResumeAlong;
    private readonly Dictionary<(string Id,long Ordinal),NavigationManeuver> handedOffActions=[];
    internal IReadOnlyList<string> HandedOffSpeechActionIds { get; private set; }=[];
    private readonly NavigationRouteProgress progress=new();
    private readonly EnvironmentPreviewPlanner cityPlanner=new();
    private readonly EnvironmentPreviewPlanner narrowPlanner=new();
    private readonly CityEntryEventBuilder cityEntries=new(log);
    private RoadTrafficRuleData? citySignData;
    private IReadOnlyList<RouteEdge>? cityRoute;
    private string? citySession;
    private string? cityFrame;
    private int cityPlanVisit = -1;
    private int cityConfirmedUntilVisit;
    private TruckLib.ScsMap.Map? map;
    private RoadPathSource? paths;
    private string? lastSpoken, signature;
    private string? connectionFailureSignature;
    private DateTimeOffset reportedAt;

    public NavigationDiagnostic Process(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now)
        => ProcessFrame(data, nearby, now).Navigation!;

    public NavDiagnosticSnapshot ProcessFrame(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now)
    {
        projection = null;
        cameraCoordinateFrame = null;
        if (!GuidanceCoordinator.IsPositionUsable(data,now))
        {
            if (guidance is null)
            {
                Coordinator.Observe(data,now);
                Coordinator.Tick(data,now);
            }
            return cameraWarnings.Collect(data, nearby, now, null, null, 0, null, data.NavigationRoute) with
            { Navigation = new("等待有效的行驶数据。") {DiagnosticState = "Waiting for valid driving data."} };
        }
        if (guidance is null) Coordinator.Observe(data, now);
        var stable = Coordinator.RouteFor(data);
        if (routePlanVersion != Coordinator.RoutePlanVersion)
        {
            ResetRoutePlanning();
            routePlanVersion = Coordinator.RoutePlanVersion;
        }
        if (cameraSession != data.SessionId)
        {
            if (cameraSession is not null) cameraWarnings.Reset();
            cameraSession = data.SessionId;
            sdkPassages.Reset();
            unavoidableProgress.Reset();
            unavoidableVisits.Clear();
            unavoidableReference = null;
        }
        int locations = RouteLocationCount, projections = ReferenceProjectionCount, assemblies = CameraStructureBuildCount;
        if (Coordinator.LastQueued("navigation") is null) lastSpoken = null;
        var diagnostic = Collect(data, nearby, now, stable);
        var cameras = cameraWarnings.Collect(data, nearby, now, paths, projection, referenceOriginAlongMeters, cameraCoordinateFrame,
            stable);
        cameras = cameras with { PlanningWork = new(RouteLocationCount - locations,
            ReferenceProjectionCount - projections, CameraStructureBuildCount - assemblies) };
        if (guidance is not null) return cameras with { Navigation = diagnostic };
        Coordinator.Tick(data, now);
        foreach (var due in Coordinator.LatestTriggers.Where(r => r.Source == "navigation" && r.Disposition == TriggerDisposition.Queued)
                     .OrderBy(r => r.Trigger.Priority))
        {
            lastSpoken = due.Trigger.Text;
            log?.Invoke("Navigation instruction: " + lastSpoken + " current junction=" + diagnostic.Upcoming.FirstOrDefault()?.Id + "; next maneuver=" + diagnostic.Next?.Id);
        }
        return cameras with { Navigation = diagnostic with { LastSpoken = lastSpoken } };
    }

    private NavigationDiagnostic Collect(GameDataSnapshot data, NearbyMapSnapshot nearby, DateTimeOffset now, NavigationRouteState stable)
    {
        var vehicle = data.Vehicle!;
        bool mapChanged=mapIdentity is null||!mapIdentity.Matches(nearby);
        RebuiltSpeechActionIds=[];
        HandedOffSpeechActionIds=[];
        rebuiltReferences.Clear();
        using var oldPaths=mapChanged?paths:null;
        if(mapChanged)
        {
            mapIdentity=new(nearby);map=nearby.Map;
            paths=new RoadPathSource(nearby,log,confirmInOrder:true);
            paths.InheritRoute(oldPaths);
            windowEvidence=null;
            unavoidableReference=null;
        }
        var position = new Vector3((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z);
        if (stable.Availability != RouteAvailability.Available)
        {
            if (stable.Availability == RouteAvailability.None)
            {
                sdkPassages.Reset();
                LocateUnavoidable(nearby, data, position, vehicle.ForwardDirection);
            }
            return Suspend(stable.Availability == RouteAvailability.None
                ? "未设置游戏导航路线，转向提示暂挂。" : "等待有效的游戏导航路线。", now,
                stable.Availability == RouteAvailability.None ? "No game route set; turn prompts suspended." : "Waiting for a valid game route.");
        }
        if (unavoidableVisits.Count > 0)
        {
            unavoidableVisits.Clear();
            unavoidableProgress.Reset();
            unavoidableReference = null;
        }
        var sdkRoute=stable.FullRoute;
        if(!ReferenceEquals(transportRoute,sdkRoute)||!ReferenceEquals(transportIndex,nearby.Ferries))
        {
            transportRoute=sdkRoute;
            transportIndex=nearby.Ferries;
            foreach(var leg in transportIndex?.OnRoute(sdkRoute)??[])
                transportPassages.Add(new(stable.FirstNodeOrdinal+leg.EntranceIndex,leg.EntranceUid,
                    stable.FirstNodeOrdinal+leg.ExitIndex,leg.ExitUid));
        }
        if(structureFirstNodeOrdinal!=stable.FirstNodeOrdinal)
        {
            structures.Clear();publishedStructure=null;structureFirstNodeOrdinal=stable.FirstNodeOrdinal;
        }
#if DEBUG
        if(sdkRoute.Availability!=RouteAvailability.Available)
            throw new NavigationContractException("Available navigation requires the atomically captured stable route.");
#endif
        int currentNode=stable.CurrentNodeIndex;
        paths!.SetSdkOrigin(stable.FirstNodeOrdinal);
        var components=paths.GetRouteComponents(sdkRoute,currentNode);
        // Plan known components of the stable navigation route in full before position matching.
        // Unknown map gaps keep their separate coordinate frames; they are never
        // bridged by a player-dependent route or a fabricated distance.
        var evidence=windowEvidence??=new(nearby,paths.GetNavigationGraph());
        RebuiltManeuverVisits=[];
        NavigationStructurePlan StructureFor(RouteReferenceStructure routeReference)
        {
            var component=(RouteComponent)routeReference.Route;
            int index=component.SourceNodeIndices[0];
            var (previous,oldEvidence)=structures.GetValueOrDefault(index);
            if(previous is not null&&ReferenceEquals(previous.Route,component)&&ReferenceEquals(evidence,oldEvidence))return previous;
            int changed=0;
            HashSet<int>? changedActions=null;
            if(previous?.Route is RouteComponent old)
            {
                int common=0;
                changedActions=[];
                while(common<component.Count&&common<old.Count&&component.SourceNodeRanges[common]==old.SourceNodeRanges[common]
                    &&RoutePassageEvidence.SameGeometry(component[common],old[common]))
                {
                    if(!RoutePassageEvidence.SameActions(component[common],old[common])
                        ||component[common].Junction?.IsJunction==true
                            &&(AdjacentRoadType(component,common-1)!=AdjacentRoadType(old,common-1)
                                ||AdjacentRoadType(component,common+1)!=AdjacentRoadType(old,common+1))
                        ||!evidence.For(component[common]).Same(oldEvidence!.For(old[common]))
                        ||!evidence.SameBorder(component[common],oldEvidence!)
                        ||!evidence.SameToll(component[common],oldEvidence!))
                        changedActions.Add(common);
                    common++;
                }
                foreach(var dependency in previous.Dependencies)
                    if(dependency.Issue.Keys.Any(key=>evidence.Published(key)&&!oldEvidence!.Published(key)))
                        changedActions.Add(dependency.Visit);
                if(!ReferenceEquals(evidence,oldEvidence))
                {
                    var previousFerries=oldEvidence!.FerryCalls(sdkRoute).ToHashSet();
                    var publishedFerries=evidence.FerryCalls(sdkRoute).ToHashSet();
                    previousFerries.SymmetricExceptWith(publishedFerries);
                    for(int visit=0;visit<common;visit++)
                        if(previousFerries.Any(ferry=>ferry.Entrance==component[visit].StartNodeUid||ferry.Entrance==component[visit].EndNodeUid))
                            changedActions.Add(visit);
                }
                changed=changedActions.DefaultIfEmpty(common).Min();
                if(common!=component.Count||common!=old.Count)changedActions=null;
                else
                {
                    if(!Equals(evidence.Company(component[^1].EndNodeUid),oldEvidence!.Company(old[^1].EndNodeUid)))
                        changedActions!.Add(component.Count-1);
                    if(changedActions!.Count==0&&ReferenceEquals(previous.Route,component))
                    {
                        foreach(var (_,issue) in previous.Dependencies)paths.ReportMapIssue(issue);
                        structures[index]=(previous,evidence);
                        return previous;
                    }
                    changed=changedActions.DefaultIfEmpty(common).Min();
                }
            }
            if(previous is not null&&ReferenceEquals(previous,publishedStructure)&&speechResumeAlong is {} resume)
            {
                double local=resume-referenceOriginAlongMeters;
                int visit=VisitAt(routeReference,local);
                changed=Math.Min(changed,visit);
                changedActions?.UnionWith(Enumerable.Range(visit,component.Count-visit));
            }
            var built=structurePlanner.Build(component,sdkRoute,nearby,paths,null,component.SourceNodeIndices,
                firstNodeOrdinal:stable.FirstNodeOrdinal,previous:previous,firstChangedVisit:changed,recheckVisits:changedActions,referenceStarts:routeReference.Starts);
            structures[index]=(built,evidence);
            RebuiltManeuverVisits=[..RebuiltManeuverVisits,..built.RebuiltVisits.Select(visit=>component.SourceNodeIndices[visit])];
            StructureBuildCount++;
            return built;
        }
        static string? AdjacentRoadType(RouteComponent route,int visit)
            =>visit>=0&&visit<route.Count?route[visit].RoadType:null;

        RouteReferenceStructure ReferenceFor(RouteComponent source)
        {
            if(source.Count==0)return new(RouteComponent.Empty);
            int index=source.SourceNodeIndices[0];
            var (previous,priorReference)=references.GetValueOrDefault(index);
            if(ReferenceEquals(previous,source)&&!mapChanged)return priorReference!;
            var reference=source.WithReferences((edge,visit)=>
            {
                var key=NativeRoadKey.Of(edge);
                var camera=edge.LanePaths.Count==0?nearby.CameraProjections?.For(edge)?.Reference:null;
                if(referenceEdges.TryGetValue(key,out var old)&&RoutePassageEvidence.SameGeometry(old.Source,edge))
                    camera??=old.Camera;
                if(old is not null&&RoutePassageEvidence.SameGeometry(old.Source,edge)
                    &&(old.Camera??old.Source).Points.SequenceEqual((camera??edge).Points)
                    &&(old.Camera??old.Source).SegmentStarts.SequenceEqual((camera??edge).SegmentStarts))
                {
                    if(RoutePassageEvidence.SameActions(old.Source,edge))return old.Reference;
                    var lane=old.Reference.ReferenceLane is null?null:edge.LanePaths
                        .Where((path,index)=>ReferenceEquals(old.Source.LanePaths[index],old.Reference.ReferenceLane)).Single();
                    var updated=edge with
                    {
                        Points=old.Reference.Points,SegmentStarts=old.Reference.SegmentStarts,
                        NativeCurveSpans=old.Reference.NativeCurveSpans,ControlPositions=old.Reference.ControlPositions,
                        ReferenceLane=lane
                    };
                    referenceEdges[key]=new(edge,camera,updated);
                    return updated;
                }
                ReferenceBuildCount++;
                rebuiltReferences.Add(source.SourceNodeIndices[visit]);
                var sampled=RouteReferenceStructure.Reference(nearby,edge);
                referenceEdges[key]=new(edge,camera,sampled);
                return sampled;
            });
            if(ReferenceEquals(previous,source)&&priorReference is not null
                &&reference.Zip(priorReference.Route).All(pair=>ReferenceEquals(pair.First,pair.Second)))return priorReference;
            var built=new RouteReferenceStructure(reference,previous:priorReference);
            references[index]=(source,built);
            return built;
        }
        foreach(var component in components)StructureFor(ReferenceFor(component));
        RouteLocationCount++;
        var (located, visit) = paths!.LocateRouteVisit(position, vehicle.ForwardDirection, sdkRoute, currentNode);
        var reference=ReferenceFor(located);
        var route = (RouteComponent)reference.Route;
        projection = Project(reference, visit, position);
        if (projection is { } confirmed) projection = confirmed with { PassageIds = sdkPassages.Update(route, confirmed.Visit, stable) };
        double? along = projection?.Along;
        bool yardApproach=false;double exitDistance=0;
        if(along is null)
        {
            var areas=nearby.FreeNavigationAreas.Where(a=>a.Contains(position)).ToArray();
            if(areas.Length==1&&stable.CurrentNode is {} first&&areas[0].ExitNodes.Contains(first.Uid))
            {
                var entry=paths.GetRouteEntry(sdkRoute,currentNode,currentNode);
                if(entry is not null && entry.Route[entry.VisitIndex].Id.StartsWith("prefab:",StringComparison.Ordinal))
                {
                    var exit=entry.Route[entry.VisitIndex].EntryInterface;var delta=exit-position;
                    exitDistance=new Vector2(delta.X,delta.Z).Length();
                    if(exitDistance>0 && exitDistance<=100 && Math.Abs(delta.Y)<=3
                        && Vector3.Dot(Vector3.Normalize(new(delta.X,0,delta.Z)),vehicle.ForwardDirection)>=.5f)
                    {
                        var yard=ReferenceFor(entry.Route);
                        reference=yard;route=(RouteComponent)yard.Route;along=yard.Starts[entry.VisitIndex]-exitDistance;yardApproach=true;
                    }
                }
            }
        }
        if (along is null)
        {
            return Suspend("当前位置未唯一匹配连续导航道路，暂不提示转向。", now,
                "Current position does not match a unique continuous route; turn prompts suspended.");
        }
        var structure=StructureFor(reference);
        if(!ReferenceEquals(publishedStructure,structure))
        {
            ReportConnectionFailure(structure.Route,structure.ConfirmedUntil,structure.Unresolved,structure.UnresolvedAlong);
            foreach(var issue in structure.Forks)
                log?.Invoke($"Unresolved road fork: {issue.Prefab}, entrance={issue.EntryNode:X16}, outlet={issue.ExitNode:X16}; {issue.Reason}");
        }
        var referenceLanes=reference.Lanes;
        bool structuralUpdate=!ReferenceEquals(publishedStructure,structure)||planningSession!=data.SessionId||publishedGeneration!=stable.GeometryGeneration;
        var progressFrame=progress.TryAlign(data.SessionId,stable.GeometryGeneration,route,structure,
            along.Value,structuralUpdate,yardApproach,projection,eventPlanner.HasPublished(data.SessionId,stable.ContinuityGeneration),
            stable.FirstNodeOrdinal,transportPassages);
        if(progressFrame is null)
        {
            projection=null;
            return Suspend("等待确认车辆在原导航路线中的沿程位置。",now,
                "Waiting to align position with the published navigation route.");
        }
        double routeOrigin = progressFrame.RouteOrigin, playerAlong = progressFrame.PlayerAlong;
        along=playerAlong-routeOrigin;
        referenceOriginAlongMeters = routeOrigin;
        cameraCoordinateFrame = progressFrame.CoordinateFrame;
        var upcoming = progressFrame.Upcoming;
        var next = progressFrame.Next;
        var componentEnd = progressFrame.CurrentPassageEnd;
        var merges=structure.Merges.Select(m=>m with{DistanceMeters=m.DistanceMeters-along.Value,
            EndDistanceMeters=m.EndDistanceMeters-along.Value}).Where(m=>m.DistanceMeters>=0).ToArray();
        bool defer=componentEnd is not null&&progressFrame.CurrentJunction is not null&&next is not null&&progressFrame.CurrentJunction!=next.JunctionId;
        if(citySession!=data.SessionId){cityEntries.Reset();citySession=data.SessionId;}
        if(cityFrame!=progressFrame.CoordinateFrame)
        {
            cityPlanner.Reset();
            narrowPlanner.Reset();cityFrame=progressFrame.CoordinateFrame;
            citySignData=null;
        }
        if (structuralUpdate)
        {
            double? initialEnd=componentEnd is {} end?routeOrigin+end:null;
            bool tail=!yardApproach&&(progressFrame.LastActionEnd??0)<progressFrame.ContinuationEnd;
            var coordinates=progressFrame.CoordinateFrame;
            long generation=stable.ContinuityGeneration;
            bool continuing=eventPlanner.CanContinue(data.SessionId,coordinates,generation);
            if(!continuing)handedOffActions.Clear();
            var planned=progressFrame.PlannedActions;
            if(continuing&&speechResumeAlong is {} retry)
            {
                // Retrying an action may find the vehicle between its action and end points.
                planned=[..structure.Actions.Where(action=>!action.HasSdkVisitIdentity&&action.Kind!=ManeuverKind.Straight&&action.DistanceMeters<along.Value
                        &&action.EndDistanceMeters>=along.Value&&routeOrigin+(action.EntryDistanceMeters??action.DistanceMeters)>=retry-.0001)
                    .Select(action=>NavigationRouteProgress.Relative(action,along.Value)),..planned];
            }
            var passageIds=projection?.PassageIds??sdkPassages.Update(route,VisitAt(reference,along.Value),stable);
            var changes=SpeechActions(planned,reference,along.Value,playerAlong,stable.FirstNodeOrdinal,passageIds,continuing,out var conflict);
            var spans=structure.UnresolvedSpans.Select(span=>span with
                {StartMeters=routeOrigin+span.StartMeters,EndMeters=routeOrigin+span.EndMeters}).ToList();
            if(conflict is not null)spans.Add(conflict);
            double continuationEnd=routeOrigin+progressFrame.ContinuationEnd;
            double routeEnd=Math.Min(routeOrigin+structure.ActionConfirmedUntil,conflict?.StartMeters??double.PositiveInfinity);
            bool endKnown=structure.Actions.Any(action=>action.Kind is ManeuverKind.Destination or ManeuverKind.BoardFerry);
            var plan=continuing
                ?eventPlanner.Continue(eventPlanner.ConfirmIncrement(data.SessionId,playerAlong,changes,Coordinator.Scheduler,
                    coordinates,initialEnd,generation,[],spans,routeEnd,endKnown),data.SessionId,vehicle.ReceivedAt,
                    playerAlong,true,tail,Coordinator.Scheduler,coordinates,initialEnd,continuationEnd,spans,routeEnd)
                :eventPlanner.Build(data.SessionId,vehicle.ReceivedAt,playerAlong,changes,true,false,tail,
                    Coordinator.Scheduler,coordinates,initialEnd,false,continuationEnd,generation,[],spans,routeEnd,endKnown);
            speechResumeAlong=plan.NavigationResumeAlong;
            var confirmedChanges=changes.Where(action=>eventPlanner.IsFinalized(action)).ToArray();
            HandedOffSpeechActionIds=confirmedChanges.Select(action=>action.Id).ToArray();
            foreach(var action in changes.Except(confirmedChanges))
                handedOffActions.Remove((action.Id,action.PlanningVisitOrdinal!.Value));
            Coordinator.Publish(plan);
            if(speechResumeAlong is {} stop)
            {
                double localStop=stop-routeOrigin;
                int firstPending=VisitAt(reference,localStop);
                var facts=structure.Actions.Where(action=>action.DistanceMeters<localStop
                    ||action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage&&action.EndDistanceMeters<=localStop).ToArray();
                if(facts.Length!=structure.Actions.Count)
                {
                    structure=structure with
                    {
                        Actions=facts,
                        NativeActions=structure.NativeActions.Where(item=>item.Action.DistanceMeters<localStop
                            ||item.Action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage&&item.Action.EndDistanceMeters<=localStop).ToArray(),
                        FirstPendingVisit=Math.Min(structure.FirstPendingVisit??firstPending,firstPending)
                    };
                    structures[route.SourceNodeIndices[0]]=(structure,evidence);
                    upcoming=upcoming.Where(action=>action.DistanceMeters+along.Value<localStop
                        ||action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage&&action.EndDistanceMeters+along.Value<=localStop).ToArray();
                    next=upcoming.FirstOrDefault(NavigationEventPlanner.IsNavigationAction);
                }
            }
            RebuiltSpeechActionIds=eventPlanner.RebuiltSpeechActionIds;
            EventPlanBuildCount++;
        }
        var signData = nearby.Data is null ? nearby.RoadTrafficRules : nearby.RoadTrafficRules.RequireProjection();
        var signIndex = signData.SignProjections;
        bool signUpdate = structuralUpdate || !ReferenceEquals(citySignData, signData) || !ReferenceEquals(cityRoute, route)
            || projection is { } locatedSignVisit && locatedSignVisit.Visit != cityPlanVisit && locatedSignVisit.Visit >= cityConfirmedUntilVisit;
        if (signUpdate)
        {
            citySignData = signData;
            cityRoute = route;
            cityPlanVisit = projection?.Visit ?? -1;
            cityConfirmedUntilVisit = signIndex?.FixedStations == true && cityPlanVisit >= 0 ? cityPlanVisit : route.Count;
            while (cityConfirmedUntilVisit < route.Count && signIndex!.Contains(route[cityConfirmedUntilVisit])) cityConfirmedUntilVisit++;
        }
        double? cityAlong = projection is { } cityVisit && (signIndex?.FixedStations != true || signIndex.Contains(route[cityVisit.Visit]))
            ? playerAlong : null;
        if (signUpdate && cityAlong.HasValue)
        {
            var previousCityRoute=planningSession==data.SessionId&&publishedGeneration==stable.GeometryGeneration?publishedStructure?.Route as RouteComponent:null;
            if(signData.SignProjections?.FixedStations == true || previousCityRoute is not null&&(!route.Any(e=>e.ObservedLane is not null)
                ||!previousCityRoute.SourceNodeIndices.SequenceEqual(route.SourceNodeIndices)))previousCityRoute=null;
            var entries=cityEntries.Build(route,cityAlong.Value,signData,routeOrigin,nearby.PrefabPaths,previousCityRoute,out var removedEntries,
                    firstVisit: projection!.Visit, sharedReference: true)
                .Select(e=>e with{Id=e.Id+"#"+progressFrame.CoordinateFrame}).ToArray();
            var withdrawn=removedEntries.Select(id=>id+"#"+progressFrame.CoordinateFrame).ToArray();
            foreach(string id in withdrawn)cityPlanner.Withdraw(id);
            var city=cityPlanner.Build(CityEntryEventBuilder.Kind,cityAlong.Value,entries,Coordinator.Scheduler,true);
            Coordinator.Publish(new(CityEntryEventBuilder.Kind,data.SessionId,cityAlong.Value,true,vehicle.ReceivedAt,city.Sequences)
                {CoordinateFrame=progressFrame.CoordinateFrame,ReplacedSequenceIds=withdrawn});
        }
        if (cityAlong is null)
        {
            citySignData = null;
            Coordinator.Suspend(CityEntryEventBuilder.Kind);
        }
        else Coordinator.UpdateProgress(CityEntryEventBuilder.Kind,data.SessionId,cityAlong.Value,vehicle.ReceivedAt,true);
        if (signUpdate)
        {
            var narrow=NarrowRoadEventBuilder.Build(route,nearby.RoadTrafficRules,routeOrigin)
                .Select(e=>e with{Id=e.Id+"#"+progressFrame.CoordinateFrame}).ToArray();
            var narrowPlan=narrowPlanner.Build(NarrowRoadEventBuilder.Kind,playerAlong,narrow,Coordinator.Scheduler,true);
            Coordinator.Publish(new(NarrowRoadEventBuilder.Kind,data.SessionId,playerAlong,true,vehicle.ReceivedAt,narrowPlan.Sequences){CoordinateFrame=progressFrame.CoordinateFrame});
        }
        if(progressFrame.SdkPosition is {} sdkPosition)
            Coordinator.Timeline.ObservePassage("navigation",sdkPosition,vehicle.ReceivedAt);
        foreach(string source in new[]{"navigation",NarrowRoadEventBuilder.Kind})
            Coordinator.UpdateProgress(source,data.SessionId,playerAlong,vehicle.ReceivedAt,true);
        if(guidance is not null)lastSpoken=Coordinator.LastPlayed("navigation");
        publishedStructure=structure;planningSession=data.SessionId;publishedGeneration=stable.GeometryGeneration;
        PlayerStatus state = yardApproach ? new("货场出口方向提示（距出口采用直线距离）。", "Guiding toward the company exit using direct distance.")
            : defer ? new("正在通过当前路口。", "Passing through the current junction.")
            : next is not null ? new("沿游戏导航路线提供基础路口提示。", "Providing junction guidance along the game route.")
            : progressFrame.ConfirmedContinuation ? new("当前可见路线没有非直行动作，沿当前道路行驶，等待下一操作提示。", "No turn on the visible route; continue on the current road.")
            : new("当前连续路径内没有可确认的普通路口操作。", "No confirmed ordinary junction maneuver on the continuous path.");
        var actions = upcoming;
        var nextAction = actions.FirstOrDefault(NavigationEventPlanner.IsNavigationAction);
        if (nextAction?.Kind == ManeuverKind.ApproachBorderStation) state = new(NavigationPrompts.BorderApproachText, "Approaching a border station.");
        if (nextAction?.Kind == ManeuverKind.ApproachTollGate) state = new(NavigationPrompts.TollApproachText, "Approaching a toll gate.");
        Report(state, nextAction, now);
        return new(state.Text, nextAction, lastSpoken) { DiagnosticState = state.Diagnostic, ReferenceLanes = referenceLanes, LaneMerges = merges, RoadForks=structure.Forks, Upcoming = actions, ConfirmedAheadMeters = progressFrame.ConfirmedAhead, DeferredUntilJunctionExit = defer };
    }

    private RouteReferenceProjection? Project(RouteReferenceStructure reference, int? visit, Vector3 position)
    {
        if (visit is not null) ReferenceProjectionCount++;
        return reference.Project(visit, position);
    }

    private void LocateUnavoidable(NearbyMapSnapshot nearby, GameDataSnapshot data, Vector3 position, Vector3 heading)
    {
        RouteLocationCount++;
        var (path, visit) = paths!.LocateUnavoidableVisit(position, heading);
        if (visit is null) return;
        if (unavoidableReference is null || !path.Select(NativeRoadKey.Of).SequenceEqual(unavoidableReference.Route.Select(NativeRoadKey.Of)))
        {
            var nextVisits = new Dictionary<NativeRoadKey, long>();
            foreach (var edge in path)
            {
                var key = NativeRoadKey.Of(edge);
                nextVisits.Add(key, unavoidableVisits.TryGetValue(key, out long existing) ? existing : ++nextUnavoidableVisit);
            }
            unavoidableVisits = nextVisits;
            unavoidableReference = new(path.Select(edge => RouteReferenceStructure.Reference(nearby, edge)).ToArray(),
                path.Select(edge => nextVisits[NativeRoadKey.Of(edge)]).ToArray());
            unavoidableOrigin = unavoidableProgress.Update(data.SessionId, unavoidableReference.Route, 0);
        }
        projection = Project(unavoidableReference, visit, position);
        referenceOriginAlongMeters = unavoidableOrigin;
        cameraCoordinateFrame = "unavoidable:" + unavoidableProgress.Frame;
    }

    // Missing map tails are normal. A failure inside the already constructed
    // continuous graph is different: retain the physical edge identities for replay diagnosis.
    private void ReportConnectionFailure(IReadOnlyList<RouteEdge> route,double confirmedUntil,
        bool unresolved,double unresolvedAlong)
    {
        double total=route.Sum(r=>RouteGeometry.Length(r));
        string? failure=null;
        if(unresolved||confirmedUntil<total-.01)
        {
            double at=unresolved?Math.Min(confirmedUntil,unresolvedAlong):confirmedUntil;
            double offset=0;RouteEdge? edge=null;
            foreach(var candidate in route)
            {
                double end=offset+RouteGeometry.Length(candidate);
                if(end>at+.001){edge=candidate;break;}offset=end;
            }
            failure=$"{edge?.Id}:{edge?.StartNodeUid:X16}:{edge?.EndNodeUid:X16}:{unresolved}";
            if(failure!=connectionFailureSignature)
                log?.Invoke($"Route connection resolution failed inside the loaded continuous route: object={edge?.Id}, entrance={edge?.StartNodeUid:X16}, outlet={edge?.EndNodeUid:X16}, reason={(unresolved?"merge or fork structure unresolved":"native geometry or junction connection unresolved")}.");
        }
        connectionFailureSignature=failure;
    }

    public NavigationDiagnostic Suspend(string state, DateTimeOffset now)
        => Suspend(state, now, "Navigation suspended.");

    internal NavigationDiagnostic Suspend(string state, DateTimeOffset now, string diagnostic)
    {
        return SuspendNavigation(new(state, diagnostic), now);
    }

    private NavigationDiagnostic SuspendNavigation(PlayerStatus state, DateTimeOffset now)
    {
        SuspendSources();
        if(guidance is null)Coordinator.ClearPreparation();
        Report(state, null, now);
        return new(state.Text, null, lastSpoken) { DiagnosticState = state.Diagnostic };
    }

    private void SuspendSources()
    {
        // Freeze triggers while leaving already queued speech with the player.
        Coordinator.Suspend("navigation");
        Coordinator.Suspend(CityEntryEventBuilder.Kind);
        Coordinator.Suspend(NarrowRoadEventBuilder.Kind);
    }

    private void Report(PlayerStatus state, NavigationManeuver? next, DateTimeOffset now)
    {
        string current = state.Diagnostic + ":" + next?.Id;
        if (signature == current && now - reportedAt < TimeSpan.FromSeconds(30)) return;
        signature = current;
        reportedAt = now;
        log?.Invoke("Navigation status: " + state.Diagnostic + (next is null ? "" :
            FormattableString.Invariant($" next={next.Kind}, by road={next.DistanceMeters:F0} m, junction={next.Id}")));
    }

    internal void ResumeRouteSession(string nextSession)
    {
        cameraSession = nextSession;
        citySession = nextSession;
        progress.ResumeRouteSession(nextSession);
        eventPlanner.ResumeAfterFerry(nextSession);
        projection = null;
        cameraCoordinateFrame = null;
    }

    public void Reset()
    {
        if (guidance is null) Coordinator.Reset();
        ResetRoutePlanning();
        routePlanVersion = Coordinator.RoutePlanVersion;
    }

    private IReadOnlyList<NavigationManeuver> SpeechActions(IReadOnlyList<NavigationManeuver> actions,
        RouteReferenceStructure reference,double along,double playerAlong,long firstNodeOrdinal,IReadOnlyList<long> passageIds,bool continuing,
        out NavigationUnresolvedSpan? conflict)
    {
        var route=(RouteComponent)reference.Route;
        var changes=new List<NavigationManeuver>();
        conflict=null;
        var finalized=continuing?handedOffActions.Where(pair=>eventPlanner.IsFinalized(pair.Key.Id,pair.Key.Ordinal))
            .ToLookup(pair=>pair.Key.Ordinal,pair=>pair.Value):null;
        foreach(var original in actions)
        {
            double entry=along+(original.EntryDistanceMeters??original.DistanceMeters);
            int entryVisit=VisitAt(reference,entry);
            long ordinal=firstNodeOrdinal+route.SourceNodeIndices[entryVisit];
            var action=SpecialStructureRouteRanges.BindPassage(original,passageIds,entryVisit) with{PlanningVisitOrdinal=ordinal};
            double? Station(double? meters)=>meters is {} value?Math.Round(playerAlong+value,6):null;
            var evidence=action with
            {
                DistanceMeters=Station(action.DistanceMeters)!.Value,EntryDistanceMeters=Station(action.EntryDistanceMeters),
                EndDistanceMeters=Station(action.EndDistanceMeters),SpeechSequenceStartDistanceMeters=Station(action.SpeechSequenceStartDistanceMeters),
                ApproachInterval=action.ApproachInterval is {} interval
                    ?new(Station(interval.StartMeters)!.Value,Station(interval.EndMeters)!.Value):null
            };
            var key=(action.Id,ordinal);
            var fixedAction=finalized?[ordinal].FirstOrDefault(candidate=>candidate.Id==action.Id);
            var changedKind=finalized?[ordinal].FirstOrDefault(candidate=>NavigationEventPlanner.IsNavigationAction(candidate)
                &&NavigationEventPlanner.IsNavigationAction(action)&&candidate.JunctionId==action.JunctionId
                &&candidate.ExecutionOnly==action.ExecutionOnly&&candidate.SpeechSequenceOrder==action.SpeechSequenceOrder
                &&Math.Abs(candidate.DistanceMeters-evidence.DistanceMeters)<.001);
            if(fixedAction is not null||changedKind is not null&&changedKind.Id!=evidence.Id)
            {
                if(fixedAction is not null&&SamePublishedEvidence(fixedAction,evidence))continue;
                var previousEvidence=fixedAction??changedKind!;
                double boundary=Math.Min(previousEvidence.EntryDistanceMeters??previousEvidence.DistanceMeters,
                    evidence.EntryDistanceMeters??evidence.DistanceMeters);
                if(conflict is null||boundary<conflict.StartMeters)
                {
                    conflict=new(boundary,Math.Max(boundary,evidence.EndDistanceMeters??evidence.DistanceMeters));
                    log?.Invoke($"Navigation evidence contradicts published action {previousEvidence.Id} at visit {ordinal}; waiting before {action.Id}.");
                }
                continue;
            }
            if(!handedOffActions.TryGetValue(key,out var previous)||evidence!=previous)
            {
                handedOffActions[key]=evidence;
                changes.Add(action);
            }
        }
        return changes;
    }

    private static bool SamePublishedEvidence(NavigationManeuver a,NavigationManeuver b)
    {
        bool SameStation(double? x,double? y)=>x==y||x.HasValue&&y.HasValue&&Math.Abs(x.Value-y.Value)<.001;
        bool SameFork(RoadForkInstruction? x,RoadForkInstruction? y)=>x==y||x is not null&&y is not null
            &&x with{EntryOrders=[],DedicatedOrders=[]}==y with{EntryOrders=[],DedicatedOrders=[]}
            &&x.EntryOrders.SequenceEqual(y.EntryOrders)&&x.DedicatedOrders.SequenceEqual(y.DedicatedOrders);
        return SameStation(a.DistanceMeters,b.DistanceMeters)&&SameStation(a.EntryDistanceMeters,b.EntryDistanceMeters)
            &&SameStation(a.EndDistanceMeters,b.EndDistanceMeters)
            &&SameStation(a.SpeechSequenceStartDistanceMeters,b.SpeechSequenceStartDistanceMeters)
            &&SameStation(a.ApproachInterval?.StartMeters,b.ApproachInterval?.StartMeters)
            &&SameStation(a.ApproachInterval?.EndMeters,b.ApproachInterval?.EndMeters)&&SameFork(a.ForkInstruction,b.ForkInstruction)
            &&a with{DistanceMeters=0,EntryDistanceMeters=null,EndDistanceMeters=null,SpeechSequenceStartDistanceMeters=null,
                ApproachInterval=null,ForkInstruction=null}
                ==b with{DistanceMeters=0,EntryDistanceMeters=null,EndDistanceMeters=null,SpeechSequenceStartDistanceMeters=null,
                    ApproachInterval=null,ForkInstruction=null};
    }

    private static int VisitAt(RouteReferenceStructure reference,double station)
    {
        int low=0,high=reference.Route.Count-1;
        while(low<high)
        {
            int middle=(low+high+1)/2;
            if(reference.Starts[middle]<=station+.0001)low=middle;
            else high=middle-1;
        }
        return low;
    }

    private void ResetRoutePlanning()
    {
        cameraWarnings.Reset();
        transportPassages.Clear();transportRoute=null;transportIndex=null;
        sdkPassages.Reset();cameraSession=null;
        references.Clear();referenceEdges.Clear();windowEvidence=null;unavoidableProgress.Reset();unavoidableVisits.Clear();unavoidableReference=null;projection=null;
        cameraCoordinateFrame=null;referenceOriginAlongMeters=0;unavoidableOrigin=0;
        citySignData=null;cityRoute=null;cityPlanVisit=-1;cityConfirmedUntilVisit=0;
        planningSession=null;speechResumeAlong=null;handedOffActions.Clear();eventPlanner.Reset();progress.Reset();narrowPlanner.Reset();cityPlanner.Reset();cityEntries.Reset();citySession=null;cityFrame=null;
        structures.Clear();publishedStructure=null;publishedGeneration=-1;mapIdentity=null;structureFirstNodeOrdinal=0;
        connectionFailureSignature=null;
        map = null;
        paths?.Dispose();paths = null;
        lastSpoken = signature = null;
    }

    public void Dispose() => Reset();
}
