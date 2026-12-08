namespace LinkEts2Nav.Runtime;

/// <summary>Only the playback owner's gate may access this ledger. Queueing never confirms spoken content.</summary>
internal sealed class SpeechPlaybackCoverage
{
    private readonly HashSet<(string Source,string Trigger)> spoken=[];
    private readonly HashSet<(string Source,string Sequence)> ended=[];
    public bool IsSpoken(string source,string trigger)=>spoken.Contains((source,trigger));
    public bool IsFinished(QueuedGuidanceSpeech speech)=>ended.Contains((speech.Source,speech.SequenceId));
    public void End(string source,string sequence)=>ended.Add((source,sequence));
    public void Confirm(QueuedGuidanceSpeech speech)=>spoken.Add((speech.Source,speech.TriggerId));
    public void Reset(){spoken.Clear();ended.Clear();}
}
