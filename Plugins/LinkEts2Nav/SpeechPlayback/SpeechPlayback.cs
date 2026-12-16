namespace LinkEts2Nav.Playback;

public sealed class SpeechInstance
{
    internal SpeechInstance() { }
}

public sealed class SpeechTemplate
{
    // Keep construction behind Create so a generic new() cannot bypass the planner approvals (NAV002).
    private SpeechTemplate() { }

    public static SpeechTemplate Create() => new();

    public SpeechInstance CreateInstance() => throw new NotImplementedException();
}

public sealed class SpeechPlayback
{
    internal SpeechPlayback() { }

    public void Prepare(SpeechInstance speech) => throw new NotImplementedException();
}
