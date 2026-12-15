namespace LinkEts2Nav.Playback;

public sealed class SpeechInstance
{
    internal SpeechInstance() { }
}

public sealed class SpeechTemplate
{
    public SpeechInstance CreateInstance() => throw new NotImplementedException();
}

public sealed class SpeechPlayback
{
    internal SpeechPlayback() { }

    public void Prepare(SpeechInstance speech) => throw new NotImplementedException();
}
