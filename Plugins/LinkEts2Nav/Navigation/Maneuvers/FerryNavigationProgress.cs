using System.Numerics;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>Position selects the already planned port; it never selects a destination by proximity.</summary>
internal sealed class FerryNavigationProgress
{
    private FerryJourneyIndex? index;
    private ulong[] routeNodes=[];
    private ulong? routeGoal;
    private FerryRouteLeg? planned;
    private DateTimeOffset? entered;
    private string? observedArrivalSession;
    private bool entryReported;
    private VehicleSnapshot? previous;
    public FerryTravelExpectation? Expected {get;private set;}
    public FerryRouteLeg? EnteredLeg=>entered is not null?planned:null;
    public void Reset(){index=null;routeNodes=[];routeGoal=null;planned=null;entered=null;Expected=null;entryReported=false;previous=null;}
    public string? TakeEntryPassage()
    {
        if(entered is null||planned is null||entryReported)return null;
        entryReported=true;return planned.Id;
    }

    public void Observe(GameDataSnapshot data,NearbyMapSnapshot nearby,DateTimeOffset now)
    {
        if(data.IsTransportPending)return;
        if(data.FerryArrival is {} completed&&completed.CurrentSessionId==data.SessionId&&completed.CurrentSessionId!=observedArrivalSession)
        {Reset();observedArrivalSession=completed.CurrentSessionId;return;}
        if(data.RouteAvailability==RouteAvailability.None&&data.Vehicle?.NavigationDistanceRemainingMeters==0)
        {Reset();return;}
        if(nearby.Ferries is null||data.Vehicle is not {SdkActive:true,IsFinite:true} vehicle
            ||now<vehicle.ReceivedAt||now-vehicle.ReceivedAt>TimeSpan.FromSeconds(2))return;
        var nodes=data.Route.Nodes;
        var goal=data.Route.ConfirmedGoalUid;
        if(data.RouteAvailability==RouteAvailability.Available&&(!ReferenceEquals(index,nearby.Ferries)
            ||routeGoal!=goal||!nodes.Select(n=>n.Uid).SequenceEqual(routeNodes)))
        {
            index=nearby.Ferries;
            routeNodes=nodes.Select(n=>n.Uid).ToArray();
            routeGoal=goal;
            var candidate=index.OnRoute(data.Route).FirstOrDefault();
            // After booking, the SDK route snapshot can start at the arrival exit before placement moves.
            // Preserve the entered leg if its known destination still agrees.
            bool arrivalPrefix=entered is not null&&planned is not null&&planned.ExitUid!=0
                &&nodes.Count>0&&nodes[0].Uid==planned.ExitUid;
            bool goalChanged=planned?.GoalUid is {} previousGoal&&goal is {} newGoal&&previousGoal!=newGoal;
            if(candidate is not null&&planned?.Id==candidate.Id)
                planned=entered is null?candidate:candidate with
                {
                    ExitUid=candidate.ExitUid!=0?candidate.ExitUid:planned.ExitUid,
                    GoalUid=candidate.GoalUid??planned.GoalUid
                };
            else if(!arrivalPrefix||goalChanged)
            {planned=candidate;entered=null;Expected=null;entryReported=false;}
            else if(planned is {GoalUid:null}&&goal is not null)
                planned=planned with {GoalUid=goal};
        }
        if(planned is null)return;
        var position=new Vector3((float)vehicle.X,(float)vehicle.Y,(float)vehicle.Z);
        var areas=nearby.FreeNavigationAreas.Where(a=>a.Id==planned.Source.PrefabUid.ToString("X16")).ToArray();
        planned.Source.Entrances.TryGetValue(planned.EntranceUid,out var entrance);
        bool reversed=previous is not null&&entrance?.Crossed(previous,vehicle,false)==true;
        bool inside=areas.Any(a=>a.Contains(position))||!reversed&&(entered is not null||previous is not null&&entrance?.Crossed(previous,vehicle,true)==true);
        previous=vehicle;
        if(inside)
        {
            entered??=now;
            var arrival=nearby.FreeNavigationAreas.Where(a=>a.Id==planned.Target.PrefabUid.ToString("X16")).ToArray();
            Expected=new(planned,entered.Value,areas,arrival);
        }
        else if(entered is not null&&!vehicle.Paused)
        {entered=null;Expected=null;entryReported=false;}
    }
}
