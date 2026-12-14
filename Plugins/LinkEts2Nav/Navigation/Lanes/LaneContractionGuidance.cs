using System.Numerics;
namespace LinkEts2Nav.Core;

/// <summary>Physical same-source reductions are environment warnings; required entrance joins are navigation actions.</summary>
public static class LaneContractionGuidance
{
    internal static IEnumerable<NavigationManeuver> CreateActions(IReadOnlyList<LaneMergeObservation> merges)
    {
        // Entrance/exit navigation belongs exclusively to ComponentContinuity.
        // Only actual same-source lane reductions remain environment events.
        foreach(var merge in merges.Where(m=>m.Kind==LaneMergeKind.LaneReduction)
            .DistinctBy(m=>(m.SourceVisitIndex,m.PrefabUid,m.Position,m.Origin?.ApplicableEntryNode,
                Orders:string.Join(',',m.Origin?.ApplicableEntryLanes??[]))))
        {
            string group=merge.JunctionId??$"prefab:{merge.PrefabUid:X16}";
            var action=new NavigationManeuver(merge.Id,merge.MoveLeft==false?ManeuverKind.MergeRight:ManeuverKind.MergeLeft,
                merge.DistanceMeters,"lane","lane")
                {EndDistanceMeters=merge.EndDistanceMeters,JunctionId=group,JunctionKind=NavigationJunctionKind.Ramp,
                    HasSeparateApproachRoad=false,ApproachInterval=merge.ApproachInterval};
            string? selection=merge.ApproachLaneCount is {} count
                ?LaneInstructionFormatter.Selection(count,merge.SurvivingEntryOrders):null;
            action=action with{AnnouncementMode=NavigationAnnouncementMode.DistancePreview,
                Instruction=selection is null?"车道合并，请注意观察":"车道合并，建议提前"+selection};
            yield return action;
        }
    }
}
