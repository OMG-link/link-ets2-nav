using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

internal static class SpeechTestPlayback
{
    internal static bool TryStart(SpeechPreparationCache cache, string text, Action<string> submit)
        => TryStart(cache, new SpeechUtterance(text), submit);

    internal static bool TryStart(SpeechPreparationCache cache, SpeechUtterance cue, Action<string> submit)
    {
        var result = cache.GetResult(cue);
        return result.Audio is { } audio && cache.StartPlayback(result, () =>
        {
            submit(audio.File);
            return Task.CompletedTask;
        }) is not null;
    }
}
