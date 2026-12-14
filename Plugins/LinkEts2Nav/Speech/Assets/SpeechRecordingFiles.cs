using System.Collections.ObjectModel;

namespace LinkEts2Nav.Runtime;

internal sealed class SpeechRecordingFiles(IDictionary<string, string> files, IReadOnlySet<string> composed)
    : ReadOnlyDictionary<string, string>(files)
{
    internal IReadOnlySet<string> Composed { get; } = composed;
}
