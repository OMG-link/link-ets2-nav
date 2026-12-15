using LinkEts2Nav.Playback;

namespace LinkEts2Nav.Trigger;

internal sealed class SpeechTrigger(SpeechPlayback playback)
{
    // Called once a plan has been appended to its sequence.
    internal void OnPlanAppended(SpeechInstance speech) => playback.Prepare(speech);
}
