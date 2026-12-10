using System.Numerics;

namespace LinkEts2Nav.Map;

/// <summary>A physical port instance, not a nearest-city guess.</summary>
public sealed record FerryPort(string Id,string Name,ulong ItemUid,ulong NodeUid,Vector3 Position,
    ulong PrefabUid,IReadOnlyList<ulong> Interfaces,bool Train)
{
    internal IReadOnlyList<FreeNavigationArea> Areas {get;init;}=[];
    public Vector3 UnloadPosition {get;init;}=Position;
    internal bool AtDeparture(Vector3 pose)=>Contains(Position,pose);
    internal bool AtArrival(Vector3 pose)=>Contains(UnloadPosition,pose);

    private bool Contains(Vector3 center,Vector3 pose)=>Math.Abs(pose.Y-center.Y)<=3
        &&Vector2.Distance(new(pose.X,pose.Z),new(center.X,center.Z))<=20 || Areas.Any(area=>area.Contains(pose));
}

/// <summary>Ordered official navigation records explicitly select this transport connection.</summary>
public sealed record FerryRouteLeg(FerryPort Source,FerryPort Target,ulong EntranceUid,ulong ExitUid,ulong? GoalUid)
{
    internal int EntranceIndex { get; init; } = -1;
    internal int ExitIndex { get; init; } = -1;
    public string Id=>PassagePrefix(Source,Target)+EntranceUid.ToString("X16");
    internal static string PassagePrefix(FerryPort source,FerryPort target)=>$"ferry:{source.NodeUid:X16}:{target.NodeUid:X16}:";
}

/// <summary>One occurrence of a transport connection in the stable SDK route.</summary>
internal sealed record SdkTransportPassage(long EntranceOrdinal,ulong EntranceUid,long ExitOrdinal,ulong ExitUid);
