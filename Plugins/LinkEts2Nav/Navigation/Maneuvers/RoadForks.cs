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
