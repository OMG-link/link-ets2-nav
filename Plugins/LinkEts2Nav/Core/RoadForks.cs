namespace LinkEts2Nav.Core;

public enum ForkSignal { None, Left, Right }
public sealed record NativeForkDecision(int EntryLane,int FromCurve,int ToCurve);
public sealed record RoadForkBranch(ulong ExitNode,ForkSignal? Signal,IReadOnlyList<int> EntryLanes,
    IReadOnlyList<int> EntryOrders,IReadOnlyList<NativeForkDecision> Decisions,bool HasInheritedLane,string? Failure=null)
{
    /// <summary>Signed horizontal turn of the native outlet tangent relative to the entrance; right is positive.</summary>
    public double? ExitTurnRadians { get; init; }
}
public sealed record RoadForkInfo(ulong EntryNode,int EntryLaneCount,IReadOnlyList<RoadForkBranch> Branches,string? Failure=null);
public sealed record RoadForkInstruction(ManeuverKind Kind,bool Silent,string? Text,IReadOnlyList<int> EntryOrders,
    IReadOnlyList<int> DedicatedOrders,string? Failure=null)
{
    /// <summary>Structured side of a two-outlet lane-selection instruction; multi-outlet wording has no side.</summary>
    public NavigationSide Side { get; init; }
}
public sealed record RoadForkDiagnostic(string Prefab,ulong EntryNode,ulong ExitNode,string Reason);

/// <summary>Inherited entrance lanes select the action; lamps classify wholly new branches. Outlet order clarifies lane wording.</summary>
public static class RoadForkRules
{
    public static RoadForkInstruction Decide(RoadForkInfo info,ulong exit)
    {
        RoadForkInstruction Unknown(string reason)=>new(ManeuverKind.Straight,true,null,[],[],reason);
        if(info.Failure is {} failure)return Unknown(failure);
        var branch=info.Branches.SingleOrDefault(b=>b.ExitNode==exit);
        if(branch is null)return Unknown("The route outlet is absent from the complete native fork");
        ForkSignal? EffectiveSignal(RoadForkBranch b)=>b.HasInheritedLane?ForkSignal.None:b.Signal;
        if(EffectiveSignal(branch) is null)return Unknown(branch.Failure??"The target branch has inconsistent signals");
        var otherOrders=info.Branches.Where(b=>b.ExitNode!=exit).SelectMany(b=>b.EntryOrders).ToHashSet();
        var dedicated=branch.EntryOrders.Where(o=>!otherOrders.Contains(o)).Order().ToArray();
        if(EffectiveSignal(branch) is ForkSignal.Left or ForkSignal.Right)
            return new(EffectiveSignal(branch)==ForkSignal.Left?ManeuverKind.KeepLeft:ManeuverKind.KeepRight,false,null,branch.EntryOrders,dedicated);
        if(info.Branches.Any(b=>EffectiveSignal(b) is null))return Unknown("Other outlets have ambiguous signals, so the unsignaled branch set is incomplete");
        var unlit=info.Branches.Where(b=>EffectiveSignal(b)==ForkSignal.None).ToArray();
        if(unlit.Length==1)return new(ManeuverKind.Straight,true,null,branch.EntryOrders,dedicated);
        var selectedOrders=branch.EntryOrders.Distinct().Order().ToArray();
        var indistinguishable=unlit.Where(b=>b.EntryOrders.Distinct().Order().SequenceEqual(selectedOrders))
            .OrderBy(b=>b.ExitNode).ToArray();
        if(selectedOrders.Length>0&&indistinguishable.Length>1)
            return Unknown("Fork needs more evidence: multiple unsignaled outlets share the same available entrance lanes; "
                +$"total entrance lanes={info.EntryLaneCount}; "
                +string.Join("; ",indistinguishable.Select(b=>$"outlet={b.ExitNode:X16}, available entrance lanes (numbered from the left, starting at 1)=[{string.Join(",",b.EntryOrders.Distinct().Order().Select(o=>o+1))}]"))
                +"; verify reachability and inheritance against native paths and the site");
        if(unlit.Any(b=>!b.HasInheritedLane))return Unknown("The unsignaled branch has no independently verifiable inherited entrance lane");
        var text=LaneSelectionText(info.EntryLaneCount,branch.EntryOrders);
        if(text is null)return Unknown("Every entrance lane reaches the target unsignaled branch, so lane choice does not distinguish the outlet");
        var selection=ForkSelectionText(info,branch,text);
        return new(ManeuverKind.ChooseLanes,false,selection.Text,branch.EntryOrders,dedicated){Side=selection.Side};
    }

    private static (string Text,NavigationSide Side) ForkSelectionText(RoadForkInfo info,RoadForkBranch branch,string lanes)
    {
        if(info.Branches.Count>=3)return ("有多个相近出口，请"+lanes,NavigationSide.None);
        var other=info.Branches.Single(b=>b.ExitNode!=branch.ExitNode);
        int order=0;
        if(branch.ExitTurnRadians is double selected&&other.ExitTurnRadians is double alternative
            &&double.IsFinite(selected)&&double.IsFinite(alternative))
            order=selected.CompareTo(alternative);
        // Equal/absent headings still have an unambiguous order if their inherited lane groups do not overlap.
        if(order==0&&branch.EntryOrders.Count>0&&other.EntryOrders.Count>0)
        {
            if(branch.EntryOrders.Max()<other.EntryOrders.Min())order=-1;
            else if(branch.EntryOrders.Min()>other.EntryOrders.Max())order=1;
        }
        return order==0?("分岔口，请"+lanes,NavigationSide.None)
            :("分岔口靠"+(order<0?"左":"右")+"，"+lanes,order<0?NavigationSide.Left:NavigationSide.Right);
    }

    public static string? LaneSelectionText(int count,IReadOnlyList<int> selected)
        =>LaneInstructionFormatter.Selection(count,selected);
}
