using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

internal static class SpeechSelectionTestExtensions
{
    internal static async Task<bool> ApplyPreparedSelectionAsync(this ReloadableSpeech speech,
        SpeechPreparationCache queue, CancellationToken token = default)
    {
        await speech.PreparePending(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return speech.ApplyPending(queue, token);
    }
}
