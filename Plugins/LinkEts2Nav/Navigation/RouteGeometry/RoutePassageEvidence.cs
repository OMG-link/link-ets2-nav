using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

/// <summary>Compare the published facts of a directed passage across immutable map windows.</summary>
internal static class RoutePassageEvidence
{
    internal static bool Same(RouteEdge a,RouteEdge b)
        => SameGeometry(a,b) && SameActions(a,b);

    internal static bool SameGeometry(RouteEdge a,RouteEdge b)
        => ReferenceEquals(a,b) || a.Id==b.Id && a.StartNodeUid==b.StartNodeUid && a.EndNodeUid==b.EndNodeUid
            && a.ControlPositions==b.ControlPositions && a.ReferenceHalfWidthMeters==b.ReferenceHalfWidthMeters
            && SameItems(a.Points,b.Points) && SameItems(a.SegmentStarts,b.SegmentStarts)
            && a.NativeCurveSpans.SequenceEqual(b.NativeCurveSpans)
            && a.LanePaths.Count==b.LanePaths.Count && a.LanePaths.Zip(b.LanePaths).All(pair=>SameLane(pair.First,pair.Second));

    internal static bool SameActions(RouteEdge a,RouteEdge b)
        => ReferenceEquals(a,b) || a.RoadType==b.RoadType
            && a.IsMinorStraight==b.IsMinorStraight && a.NativeEntryTangent==b.NativeEntryTangent && a.NativeExitTangent==b.NativeExitTangent
            && SameJunction(a.Junction,b.Junction) && a.JunctionLaneExit==b.JunctionLaneExit
            && SameLayout(a.JunctionLanes,b.JunctionLanes) && SamePlan(a.JunctionLaneComponent,b.JunctionLaneComponent)
            && SameIssue(a.JunctionLaneDependency,b.JunctionLaneDependency)
            && SameIssue(a.JoinPriorityDependency,b.JoinPriorityDependency) && SameIssue(a.SplitPriorityDependency,b.SplitPriorityDependency)
            && SamePriority(a.JoinPriority,b.JoinPriority) && SamePriority(a.SplitPriority,b.SplitPriority)
            && SameFork(a.ForkInfo,b.ForkInfo) && (a.LaneConnections??[]).SequenceEqual(b.LaneConnections??[])
            && a.LanePaths.Count==b.LanePaths.Count && a.LanePaths.Zip(b.LanePaths).All(pair=>
                pair.First.NativeBranchSignal==pair.Second.NativeBranchSignal
                &&pair.First.CurveBlinkers.SequenceEqual(pair.Second.CurveBlinkers)
                &&SameNativeGeometry(pair.First.NativeGeometry,pair.Second.NativeGeometry));

    internal static bool SameIssue(MapQueryIssue? a,MapQueryIssue? b)
        => Equals(a,b) || a is MissingMapObjects m && b is MissingMapObjects n && m.Keys.SequenceEqual(n.Keys);

    private static bool SameLane(PrefabLanePath a,PrefabLanePath b)
        => ReferenceEquals(a,b) || a.PrefabUid==b.PrefabUid && a.EntryNodeUid==b.EntryNodeUid && a.ExitNodeUid==b.ExitNodeUid
            && a.EntryLane==b.EntryLane && a.ExitLane==b.ExitLane && a.EntryOrder==b.EntryOrder && a.ExitOrder==b.ExitOrder
            && a.EntryLaneCount==b.EntryLaneCount && a.ExitLaneCount==b.ExitLaneCount && a.LengthMeters==b.LengthMeters
            && a.ReverseSeams==b.ReverseSeams
            && a.CurveIndices.SequenceEqual(b.CurveIndices) && a.CurveStartPointIndices.SequenceEqual(b.CurveStartPointIndices)
            && SameItems(a.SegmentStarts,b.SegmentStarts) && SameItems(a.Points,b.Points);

    private static bool SameNativeGeometry(NativeLaneGeometry? a,NativeLaneGeometry? b)
        => ReferenceEquals(a,b) || a is not null && b is not null && a.PrefabUid==b.PrefabUid
            && a.InputCurveIndices.SequenceEqual(b.InputCurveIndices) && a.OutputCurveIndices.SequenceEqual(b.OutputCurveIndices)
            && a.Inputs.SequenceEqual(b.Inputs) && a.Outputs.SequenceEqual(b.Outputs)
            && a.ContinuationOverrides.SequenceEqual(b.ContinuationOverrides) && a.Curves.Count==b.Curves.Count && a.Curves.Zip(b.Curves).All(pair=>
                pair.First with{Next=[],Previous=[],MapIssue=null}==pair.Second with{Next=[],Previous=[],MapIssue=null}
                &&SameIssue(pair.First.MapIssue,pair.Second.MapIssue)&&pair.First.Next.SequenceEqual(pair.Second.Next)&&pair.First.Previous.SequenceEqual(pair.Second.Previous));

    private static bool SameJunction(PrefabJunctionInfo? a,PrefabJunctionInfo? b)
        => ReferenceEquals(a,b) || a is not null && b is not null
            &&a with{InterfaceWidths=[]}==b with{InterfaceWidths=[]}&&a.InterfaceWidths.SequenceEqual(b.InterfaceWidths);

    private static bool SameLayout(JunctionLaneLayout? a,JunctionLaneLayout? b)
        => ReferenceEquals(a,b) || a is not null && b is not null && a.Boundary==b.Boundary && a.Approach==b.Approach
            && a.SectionPoint==b.SectionPoint && a.SectionDirection==b.SectionDirection
            && (a.V3?.Objects??[]).SequenceEqual(b.V3?.Objects??[])
            && a.Lanes.Count==b.Lanes.Count && a.Lanes.Zip(b.Lanes).All(pair=>
                pair.First.Curve==pair.Second.Curve&&pair.First.Position==pair.Second.Position
                &&pair.First.Lateral==pair.Second.Lateral&&pair.First.Exits.SetEquals(pair.Second.Exits));

    private static bool SamePlan(JunctionV3Plan? a,JunctionV3Plan? b)
        => ReferenceEquals(a,b) || a is not null && b is not null && SameIssue(a.Missing,b.Missing)
            &&(a.InternalNodes is null?b.InternalNodes is null:b.InternalNodes is not null&&a.InternalNodes.SetEquals(b.InternalNodes))
            &&a.Diagnostics.SequenceEqual(b.Diagnostics)&&a.Layouts.Count==b.Layouts.Count&&a.Layouts.All(pair=>SameLayout(pair.Value,b.Layouts.GetValueOrDefault(pair.Key)));

    private static bool SamePriority(RoadJoinPriority? a,RoadJoinPriority? b)
        => ReferenceEquals(a,b) || a is not null && b is not null
            && a with{Measurements=[],Scores=[]}==b with{Measurements=[],Scores=[]}
            && a.Measurements.SequenceEqual(b.Measurements) && a.Scores.SequenceEqual(b.Scores);

    private static bool SameFork(RoadForkInfo? a,RoadForkInfo? b)
        => ReferenceEquals(a,b) || a is not null && b is not null
            && a.EntryNode==b.EntryNode && a.EntryLaneCount==b.EntryLaneCount && a.Failure==b.Failure
            && a.Branches.Count==b.Branches.Count && a.Branches.Zip(b.Branches).All(pair=>
                pair.First==pair.Second || pair.First.ExitNode==pair.Second.ExitNode && pair.First.Signal==pair.Second.Signal
                &&pair.First.EntryLanes.SequenceEqual(pair.Second.EntryLanes)
                &&pair.First.EntryOrders.SequenceEqual(pair.Second.EntryOrders)
                &&pair.First.Decisions.SequenceEqual(pair.Second.Decisions)
                &&pair.First.HasInheritedLane==pair.Second.HasInheritedLane&&pair.First.Failure==pair.Second.Failure
                &&pair.First.ExitTurnRadians==pair.Second.ExitTurnRadians);

    private static bool SameItems<T>(IReadOnlyList<T> a,IReadOnlyList<T> b)=>ReferenceEquals(a,b)||a.SequenceEqual(b);

    internal static bool SameSeam(NativeLaneSeamIndex? a,NativeLaneSeamIndex? b,ulong node)
    {
        if(ReferenceEquals(a,b))return true;
        if(a is null||b is null)return false;
        var lhs=a.Get(node);var rhs=b.Get(node);
        return SameIssue(lhs.Issue,rhs.Issue)
            &&(lhs.Value is null?rhs.Value is null:rhs.Value is not null&&lhs.Value.Pairs.SequenceEqual(rhs.Value.Pairs));
    }
}
