namespace LinkEts2Nav.Core;

public sealed record MergeBlinkerDecision(bool? FirstEnds,bool? MoveLeft,string Reason);

/// <summary>
/// The competing incoming curves immediately before a shared downstream chain own
/// the lamp commands at this merge. Earlier approach turns and downstream lamps do
/// not describe this conflict. Topology and lateral-position validation are callers' responsibility.
/// </summary>
public static class MergeBlinkerDirection
{
    public static MergeBlinkerDecision Classify(PrefabLanePath first,PrefabLanePath second,int sharedSuffixCount)
    {
        if(sharedSuffixCount<=0||sharedSuffixCount>=Math.Min(first.CurveIndices.Count,second.CurveIndices.Count)
            ||first.CurveBlinkers.Count!=first.CurveIndices.Count||second.CurveBlinkers.Count!=second.CurveIndices.Count)
            return new(null,null,"Native turn signal data before the merge is unavailable");
        var a=first.CurveBlinkers[^(sharedSuffixCount+1)];
        var b=second.CurveBlinkers[^(sharedSuffixCount+1)];
#if DEBUG
        if(!Enum.IsDefined(a)||!Enum.IsDefined(b))
            throw new NavigationContractException($"Prefab {first.PrefabUid:X16}: merge curves have invalid Blinker values {(int)a}/{(int)b}.");
#endif
        bool None(LaneBlinker lamp)=>lamp is LaneBlinker.NoBlinker or LaneBlinker.NoBlinkerForced;
        bool Turn(LaneBlinker lamp)=>lamp is LaneBlinker.Left or LaneBlinker.Right;
        if(Turn(a)&&None(b))return new(true,a==LaneBlinker.Left,"Only one side signals before the merge; the unsignaled path continues");
        if(None(a)&&Turn(b))return new(false,b==LaneBlinker.Left,"Only one side signals before the merge; the unsignaled path continues");
        return new(null,null,$"Native turn signals do not resolve the merge: {a}/{b}");
    }
}
