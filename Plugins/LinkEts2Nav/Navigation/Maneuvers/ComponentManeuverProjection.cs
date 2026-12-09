using System.Numerics;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Core;

public sealed record ComponentManeuverProjectionResult(IReadOnlyList<NavigationManeuver> Actions,
    IReadOnlyList<MapQueryIssue> Issues,IReadOnlyList<NavigationUnresolvedSpan> Unresolved)
{
    internal ConfirmedSilentMerge? SilentMerge { get; init; }
}

internal sealed record ConfirmedSilentMerge(ComponentBoundary Boundary,NavigationManeuver Action);

/// <summary>Maps static component facts onto one concrete route visit. It never reclassifies priority or lane survival.</summary>
public static class ComponentManeuverProjection
{
    /// <summary>Direction-bearing actions require the actual selected lane outcome. Main and Natural actions do not consume a turn.</summary>
    public static ComponentManeuverProjectionResult Build(IReadOnlyList<RouteEdge> route,int visit,
        IReadOnlyList<ComponentPassageContinuity> entryFacts,IReadOnlyList<ComponentPassageContinuity> exitFacts,PrefabLanePath? selectedPath=null)
        =>Build(route,visit,entryFacts,exitFacts,selectedPath,null,RouteGeometry.Stations(route));

    internal static ComponentManeuverProjectionResult Build(IReadOnlyList<RouteEdge> route,int visit,
        IReadOnlyList<ComponentPassageContinuity> entryFacts,IReadOnlyList<ComponentPassageContinuity> exitFacts,
        PrefabLanePath? selectedPath,ConfirmedSilentMerge? previousMerge,IReadOnlyList<double> referenceStarts,bool stopAtMissing=false)
    {
        ConfirmedSilentMerge? silentMerge=null;
        var actions=new List<NavigationManeuver>();var issues=new List<MapQueryIssue>();var unresolved=new List<NavigationUnresolvedSpan>();
        var edge=route[visit];
        bool Selected(ComponentPassageContinuity fact)=>fact.EdgeId==edge.Id&&fact.EntryNodeUid==edge.StartNodeUid&&fact.ExitNodeUid==edge.EndNodeUid;
        var selectedOutlet=exitFacts.FirstOrDefault(Selected);
        // A natural fork choice depends on how the other outlets inherit the approach lanes.
        var forkAlternatives=selectedOutlet?.Kind is ComponentContinuityKind.Main or ComponentContinuityKind.Natural
            ?exitFacts.Where(fact=>fact.PrefabUid==selectedOutlet.PrefabUid&&fact.EntryNodeUid==edge.StartNodeUid) : [];
        var arrivals=entryFacts.Where(Selected).ToArray();
        var departures=exitFacts.Where(Selected).ToArray();
        if(!WaitFor(arrivals,referenceStarts[visit]))
            foreach(var fact in arrivals)Add(fact,false);
        if(stopAtMissing&&unresolved.Any(span=>span.NeedsMapObjects))
            return new(actions,issues,unresolved){SilentMerge=silentMerge};
        double? confirmedMergeEnd=actions.Where(action=>action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage)
            .Select(action=>action.EndDistanceMeters).Max();
        double exitAction=departures.Select(fact=>Locate(fact.ActionPoint,true)??referenceStarts[visit]).DefaultIfEmpty(referenceStarts[visit]).Min();
        if(!WaitFor(departures.Concat(forkAlternatives).Distinct(),Math.Max(exitAction,confirmedMergeEnd??exitAction)))
            foreach(var fact in departures)Add(fact,true);
        var projected=actions.GroupBy(a=>(Series:a.SpeechSequenceId??a.Id,Start:a.SpeechSequenceStartDistanceMeters))
            .Select(group=>group.Count()==1?group.First():group.OrderBy(a=>a.DistanceMeters).First() with
            {DistanceMeters=group.Min(a=>a.DistanceMeters),EndDistanceMeters=group.Max(a=>a.EndDistanceMeters)})
            .OrderBy(a=>a.DistanceMeters).ToArray();
        return new(projected,issues,unresolved){SilentMerge=silentMerge};

        bool WaitFor(IEnumerable<ComponentPassageContinuity> facts,double start)
        {
            var pending=facts.Where(fact=>fact.Issue is MissingMapObjects || fact.Kind==ComponentContinuityKind.NeedsMapObjects).ToArray();
            if(pending.Length==0)return false;
            var missing=pending.Select(fact=>fact.Issue as MissingMapObjects
                ??throw new NavigationContractException($"Pending component visit {edge.Id} requires exact missing lookup keys.")).ToArray();
            issues.Add(missing.Length==1?missing[0]:new MissingMapObjects(missing.SelectMany(issue=>issue.Keys),
                "Component action needs native lookup keys."){QueryAnchor=missing[0].QueryAnchor});
            unresolved.Add(new(start,Math.Max(start,referenceStarts[visit+1])){NeedsMapObjects=true});
            return true;
        }

        void Fail(ComponentPassageContinuity fact,string reason,MapQueryIssue? directionIssue=null,bool outgoing=false)
        {
            var issue=directionIssue??fact.Issue??new MapQueryFailure(MapQueryFailureKind.UnresolvedReference,reason);
            issues.Add(issue.QueryAnchor is null?issue with{QueryAnchor=edge.Points.FirstOrDefault()}:issue);
            double start=issue is MissingMapObjects
                ? Math.Max(Locate(fact.ActionPoint,outgoing)??referenceStarts[visit],
                    actions.Where(action=>action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage)
                        .Select(action=>action.EndDistanceMeters).Max()??referenceStarts[visit])
                : referenceStarts[visit];
            unresolved.Add(new(start,Math.Max(start,referenceStarts[visit+1])){NeedsMapObjects=issue is MissingMapObjects});
        }
        void Add(ComponentPassageContinuity fact,bool outgoing)
        {
            if(!outgoing && fact.Kind==ComponentContinuityKind.UnprioritizedMerge)
            {
                var selectedEnd=selectedPath is null?fact.LifecycleEnd:fact.Lanes.Single(lane=>
                    lane.EntryOrder==selectedPath.EntryOrder&&lane.ExitOrder==selectedPath.ExitOrder
                    &&lane.CurveIndices.SequenceEqual(selectedPath.CurveIndices)).LifecycleEnd;
                string mergeId=$"merge-without-main:{edge.Id}";
                if(previousMerge is not null&&previousMerge.Boundary==selectedEnd
                    &&previousMerge.Action.Id==mergeId&&previousMerge.Action.DistanceMeters==referenceStarts[visit])
                    silentMerge=previousMerge;
                else
                {
                    if(selectedEnd is null||Locate(selectedEnd,false) is not {} passageEnd)
                        throw new NavigationContractException($"Unprioritized merge {edge.Id} lacks the selected lane's downstream boundary.");
                    silentMerge=new(selectedEnd,new(mergeId,ManeuverKind.Merge,referenceStarts[visit],edge.Id,edge.Id)
                    {
                        JunctionId=$"prefab:{fact.PrefabUid:X16}",JunctionKind=NavigationJunctionKind.Ramp,
                        EntryDistanceMeters=referenceStarts[visit],EndDistanceMeters=passageEnd,AnnouncementMode=NavigationAnnouncementMode.SilentPassage
                    });
                }
                actions.Add(silentMerge.Action);
                return;
            }
            // Group priority does not overwrite the selected lane's local death.
            // This is a projection of primitive facts, not another main-road decision.
            var local=selectedPath is null?null:fact.Lanes.FirstOrDefault(l=>l.EntryOrder==selectedPath.EntryOrder
                &&l.ExitOrder==selectedPath.ExitOrder&&l.InComponent&&l.Fate==ComponentLaneFate.Dies);
            if(fact.Kind==ComponentContinuityKind.Main&&local is not null)
                fact=fact with{Kind=ComponentContinuityKind.Hard,ActionPoint=local.Terminal,LifecycleEnd=local.LifecycleEnd,
                    Turn=local.Turn,StructuralConstraintId=local.StructuralConstraintId,Lanes=[local]};
            if(fact.Kind is ComponentContinuityKind.Unknown or ComponentContinuityKind.Singular or ComponentContinuityKind.NeedsMapObjects)
            {Fail(fact,"The component's main or side role, or the lane endpoint, is unresolved");return;}
            if(!outgoing&&fact.Kind==ComponentContinuityKind.Soft&&UsesOwnSideExit(fact))return;
            bool choose=outgoing&&(fact.Kind==ComponentContinuityKind.Natural
                ||fact.Kind==ComponentContinuityKind.Main&&fact.HasNaturalAlternative);
            if(fact.Kind==ComponentContinuityKind.Main&&!choose)
            {
                if(outgoing&&entryFacts.Any(f=>Selected(f)&&f.Kind==ComponentContinuityKind.Main))return;
                if(!outgoing&&selectedOutlet is { } outlet&&(outlet.Kind is ComponentContinuityKind.Natural
                    or ComponentContinuityKind.Hard or ComponentContinuityKind.Soft||outlet.HasNaturalAlternative))return;
                AddPassage(fact,referenceStarts[visit+1]);
                return;
            }
            var position=Locate(fact.ActionPoint,outgoing);var end=Locate(fact.LifecycleEnd,outgoing);
            if(position is null||end is null||end<position-.001)
            {Fail(fact,"The component maneuver point or actual end is outside this route visit");return;}
            string? text;ManeuverKind kind;RoadForkInstruction? fork=null;ComponentTurn? actualTurn=null;
            if(!outgoing&&fact.Kind==ComponentContinuityKind.Natural)
            {
                kind=ManeuverKind.Merge;
                text=NavigationPrompts.Action(kind);
            }
            else if(choose)
            {
                // Priority facts retain only inherited lanes. Driver advice uses
                // every player-permitted native lane of this concrete passage,
                // including lanes born upstream that still reach this outlet.
                var orders=edge.LanePaths.Select(p=>p.EntryOrder).Distinct().Order().ToArray();
                int count=fact.EntryLaneCount;
                text=LaneInstructionFormatter.Selection(count,orders);
                if(text is null)
                {
                    // All lanes constitute continuation, not a fabricated instruction to use every lane.
                    if(orders.Distinct().Count()==count&&count>0)
                    {
                        AddPassage(fact,end.Value);
                    }
                    else Fail(fact,"The valid lane set for the natural component is unresolved");
                    return;
                }
                NavigationSide side=NavigationSide.None;
                if(fact.LegalExitCount>=3)text="有多个相近出口，请"+text;
                else if(fact.LegalExitCount==2)
                {
                    var order=ExitSide(fact,exitFacts);
                    side=order;
                    text=order==NavigationSide.None?"分岔口，请"+text:
                        "分岔口靠"+(order==NavigationSide.Left?"左":"右")+"，"+text;
                }
                kind=ManeuverKind.ChooseLanes;
                fork=new(kind,false,text,orders,orders){Side=side};
            }
            else
            {
                var selectedTurn=outgoing&&fact.Kind==ComponentContinuityKind.Soft?fact.Turn:SelectedTurn(fact);
                actualTurn=selectedTurn;
                if(selectedTurn is not {Side:NavigationSide.Left or NavigationSide.Right} turn||turn.Kind==ComponentTurnKind.Unknown)
                {Fail(fact,selectedTurn?.Failure??"The component's turn side is unresolved",selectedTurn?.MapIssue,outgoing);return;}
                bool left=turn.Side==NavigationSide.Left;
                kind=fact.Kind==ComponentContinuityKind.Soft||turn.Kind==ComponentTurnKind.Forward
                    ?left?ManeuverKind.KeepLeft:ManeuverKind.KeepRight:
                    turn.Kind==ComponentTurnKind.Back?left?ManeuverKind.RearLeft:ManeuverKind.RearRight:
                    left?ManeuverKind.TurnLeft:ManeuverKind.TurnRight;
                text=NavigationPrompts.Action(kind);
            }
            LaneActionInterval? interval=null;
            if(fact.Kind==ComponentContinuityKind.Soft)
            {
                var start=Locate(fact.IntervalStart,outgoing);var finish=Locate(fact.IntervalEnd,outgoing);
                if(start is null||finish is null||finish<start-.001)
                {Fail(fact,"The soft component's actual maneuver span is outside this route visit");return;}
                interval=new(start.Value,finish.Value);
            }
            string id=$"component:{fact.EdgeId}:{(outgoing?"exit":"entry")}:{fact.Kind}";
            string? execution=!outgoing&&fact.Kind==ComponentContinuityKind.Hard
                ?text+"，注意"+(actualTurn!.Side==NavigationSide.Left?"右":"左")+"侧来车":null;
            actions.Add(new(id,kind,position.Value,edge.Id,edge.Id)
            {JunctionId=$"prefab:{fact.PrefabUid:X16}",JunctionKind=NavigationJunctionKind.Ramp,EntryDistanceMeters=referenceStarts[visit],EndDistanceMeters=end,
                Instruction=text,ExecutionInstruction=execution,ForkInstruction=fork,ApproachInterval=interval,
                UseJunctionOrdinal=outgoing && fact.LegalExitCount>=2 && interval is null && kind!=ManeuverKind.Merge,
                SpeechSequenceId=fact.StructuralConstraintId,SpeechSequenceStartDistanceMeters=fact.StructuralConstraintId is null?null:referenceStarts[visit],
                HasSeparateApproachRoad=visit>0&&NativeLaneGraph.Prefab(route[visit-1]) is null});
        }
        // Only a direction-bearing action requires a selected lane. Natural
        // choices and transparent passages have no turn to consume here.
        ComponentTurn SelectedTurn(ComponentPassageContinuity fact)
        {
            if(selectedPath is null)
                throw new ArgumentNullException(nameof(selectedPath),$"Component {fact.EdgeId} ({fact.Kind}) requires the selected lane to describe its turn.");
            var lane=fact.Lanes.FirstOrDefault(l=>l.EntryOrder==selectedPath.EntryOrder&&l.ExitOrder==selectedPath.ExitOrder
                &&(l.CurveIndices.Count==0||l.CurveIndices.SequenceEqual(selectedPath.CurveIndices)))
                ??throw new ArgumentException($"Component {fact.EdgeId} ({fact.Kind}) has no outcome for selected lane {selectedPath.EntryOrder}->{selectedPath.ExitOrder}.",nameof(selectedPath));
            return lane.Turn??throw new ArgumentException($"Component {fact.EdgeId} ({fact.Kind}) selected lane {selectedPath.EntryOrder}->{selectedPath.ExitOrder} has no turn result.",nameof(fact));
        }
        void AddPassage(ComponentPassageContinuity fact,double end)
        {
            // A sole legal outlet is a merge/transition, not a ramp junction
            // to count or remind the driver to pass straight through.
            if(fact.LegalExitCount<2)return;
            // The classifier emits every outlet for this multi-outlet
            // entrance. A missing map dependency remains a typed query issue;
            // it does not turn an unfinished side query into unsupported input.
            var sideQuery=JunctionExitSides.OtherSides(exitFacts,fact.PrefabUid,edge.StartNodeUid,edge.EndNodeUid);
            issues.AddRange(sideQuery.Issues);
            if(sideQuery.Issues.Count>0)unresolved.Add(new(referenceStarts[visit],referenceStarts[visit+1])
                {NeedsMapObjects=sideQuery.Issues.Any(issue=>issue is MissingMapObjects)});
            actions.Add(new($"component:{fact.EdgeId}:through",ManeuverKind.Straight,referenceStarts[visit],edge.Id,edge.Id)
            {JunctionId=$"prefab:{fact.PrefabUid:X16}",JunctionKind=NavigationJunctionKind.Ramp,
                EntryDistanceMeters=referenceStarts[visit],EndDistanceMeters=end,IsMainRoadContinuation=true,
                // fact may describe the entrance. The reference lane orders must
                // instead belong to this route visit's selected outlet.
                StraightExitSides=sideQuery.Sides});
        }
        bool UsesOwnSideExit(ComponentPassageContinuity fact)
        {
            var relevant=fact.Lanes.Where(l=>selectedPath is null||l.EntryOrder==selectedPath.EntryOrder);
            return relevant.Where(l=>l.Fate==ComponentLaneFate.Separates&&l.Terminal is not null)
                .Any(l=>
                {
                    var terminal=l.Terminal!;
                    var first=route.Skip(visit).FirstOrDefault(e=>e.StartNodeUid==terminal.StartNodeUid
                        &&NativeLaneGraph.Prefab(e)==Owner(terminal.EdgeId));
                    return first is not null&&first.Id==terminal.EdgeId&&first.EndNodeUid==terminal.EndNodeUid;
                });
        }
        double? Locate(ComponentBoundary? boundary,bool outgoing)
        {
            if(boundary is null||!double.IsFinite(boundary.OffsetMeters))return null;
            // An entrance looks downstream; an exit's approach may lie upstream.
            // Bind the current visit before searching in that physical direction.
            var indices=outgoing?Enumerable.Range(0,visit+1).Reverse().Concat(Enumerable.Range(visit+1,route.Count-visit-1))
                :Enumerable.Range(visit,route.Count-visit).Concat(Enumerable.Range(0,visit).Reverse());
            foreach(int i in indices)
            {
                if(route[i].Id==boundary.EdgeId&&route[i].StartNodeUid==boundary.StartNodeUid&&route[i].EndNodeUid==boundary.EndNodeUid)
                {
                    if(boundary.Interface==ComponentBoundaryInterface.Start)return referenceStarts[i];
                    if(boundary.Interface==ComponentBoundaryInterface.End)return referenceStarts[i+1];
                    double length=referenceStarts[i+1]-referenceStarts[i];
                    if(boundary.OffsetMeters<-.001||boundary.OffsetMeters>length+.001)return null;
                    return referenceStarts[i]+Math.Clamp(boundary.OffsetMeters,0,length);
                }
                // Only builder-proven interface endpoints may alias another
                // passage of the same prefab. An internal point's shared end
                // node is not evidence that the player traverses that point.
                if(boundary.InterfaceNodeUid is {} node&&Owner(boundary.EdgeId) is {} owner
                    &&NativeLaneGraph.Prefab(route[i])==owner)
                {
                    if(boundary.Interface==ComponentBoundaryInterface.Start&&route[i].StartNodeUid==node)return referenceStarts[i];
                    if(boundary.Interface==ComponentBoundaryInterface.End&&route[i].EndNodeUid==node)return referenceStarts[i+1];
                }
            }
            return null;
        }
    }
    private static string? Owner(string edgeId)=>edgeId.StartsWith("prefab:",StringComparison.Ordinal)?edgeId.Split(':')[1]:null;
    private static NavigationSide ExitSide(ComponentPassageContinuity selected,IReadOnlyList<ComponentPassageContinuity> exits)
    {
        var other=exits.Where(f=>f.ExitNodeUid!=selected.ExitNodeUid).DistinctBy(f=>f.ExitNodeUid).ToArray();
        if(other.Length!=1)return NavigationSide.None;
        if(selected.ExitTurnRadians is {} a&&other[0].ExitTurnRadians is {} b&&double.IsFinite(a)&&double.IsFinite(b)&&a!=b)
            return a<b?NavigationSide.Left:NavigationSide.Right;
        if(selected.EntryOrders.Count>0&&other[0].EntryOrders.Count>0)
        {
            if(selected.EntryOrders.Max()<other[0].EntryOrders.Min())return NavigationSide.Left;
            if(selected.EntryOrders.Min()>other[0].EntryOrders.Max())return NavigationSide.Right;
        }
        return NavigationSide.None;
    }
}
