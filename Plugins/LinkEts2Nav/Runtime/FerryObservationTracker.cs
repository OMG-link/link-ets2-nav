namespace LinkEts2Nav.Runtime;

public enum TransportKind { Ferry, Train }

public sealed record FerryTelemetrySample(bool EventFlag,string SourceId,string TargetId,ulong PaidAmount);
public sealed record FerryUseObservation(long Sequence,string SourceId,string TargetId,DateTimeOffset ObservedAt)
{
    public TransportKind Kind { get; init; }
}
public sealed record VerifiedFerryArrival(string SourceId,string TargetId,long EventSequence,
    string PreviousSessionId,string CurrentSessionId,DateTimeOffset ObservedAt)
{
    public TransportKind Kind { get; init; }
    internal string? PassagePrefix { get; init; }
    internal IReadOnlyList<LinkEts2Nav.Map.FerryRouteLeg> RouteLegs { get; init; }=[];
}

/// <summary>The native transport handlers toggle before writing their payload; confirm two equal reads.</summary>
internal sealed class FerryObservationTracker(TransportKind kind = TransportKind.Ferry)
{
    private FerryTelemetrySample? previous,pending;
    private DateTimeOffset firstEdge;
    private long sequence,edgeSequence;
    public FerryUseObservation? Latest {get;private set;}
    public void Observe(FerryTelemetrySample sample,DateTimeOffset now)
    {
        if(previous is null){previous=sample;return;} // A latched true flag is not a new event.
        if(previous.EventFlag!=sample.EventFlag){pending=sample;firstEdge=now;edgeSequence=++sequence;}
        else if(pending is not null&&now-firstEdge<=TimeSpan.FromSeconds(1))
        {
            if(pending!=sample)pending=sample;
            else if(!string.IsNullOrWhiteSpace(sample.SourceId)&&!string.IsNullOrWhiteSpace(sample.TargetId)
                &&sample.SourceId!=sample.TargetId)
            {
                Latest=new(edgeSequence,sample.SourceId,sample.TargetId,firstEdge) { Kind = kind };
            }
        }
        else pending=null;
        // A native edge can expose the previous nonempty payload first; keep this
        // bounded candidate open for the writer to finish, even after two equal reads.
        // Payload changes outside that edge window are never transport evidence.
        previous=sample;
    }
    public void Reset(){previous=pending=null;Latest=null;}
}
