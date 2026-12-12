using System.Collections.Frozen;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime.SpeechFiles;

namespace LinkEts2Nav.Runtime;

/// <summary>Owns the validated speech snapshot and worker for one plugin session.</summary>
public sealed class ReloadableSpeech : ISpeechPreparationSynthesizer, ISpeechSynthesisDiagnostics
{
    private readonly ISpeechSynthesizer worker;
    private readonly SpeechPackSettings settings;
    private readonly KokoroNameIndex? nameIndex;
    private readonly IReadOnlySet<string> navigationRecordings;
    private readonly bool preparedOnly;
    public IReadOnlyDictionary<string, string> Fixed { get; }
    public IReadOnlySet<string> Names { get; }
    public bool? LastCacheHit => (worker as ISpeechSynthesisDiagnostics)?.LastCacheHit;

    public ReloadableSpeech(SpeechOptions options, SpeechPackSettings settings, Action<string>? log = null,
        Func<SpeechOptions, ISpeechSynthesizer>? create = null)
    {
        this.settings = settings;
        preparedOnly = options.PreparedSpeechOnly;
        var (source, startup, restored) = settings.Recover(options.PackDirectory, log);
        Fixed = startup.Fixed;
        Names = startup.Names.Keys.ToFrozenSet(StringComparer.Ordinal);
        navigationRecordings = startup.Navigation;
        nameIndex = KokoroNameIndex.Load(options, log);
        try
        {
            worker = (create ?? (value => new KokoroSpeechProcess(value)))(new()
            {
                Enabled = options.Enabled, PreparedSpeechOnly = preparedOnly, ModelDirectory = options.ModelDirectory,
                WorkerPath = options.WorkerPath, CacheDirectory = options.CacheDirectory, Voice = options.Voice,
                Threads = options.Threads, PackDirectory = startup.Directory
            });
        }
        catch
        {
            nameIndex?.Dispose();
            throw;
        }
        if (startup.Id is null) return;
        if (!restored)
            try { settings.RecordStartup(source, startup); }
            catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
            { log?.Invoke($"Could not save the restored speech pack selection: {error.Message}"); }
        settings.MarkActive(source);
    }

    internal bool CanSpeakName(PlaceSpeechValue name) => HasRecording(name.AudioKey, name: true)
        || nameIndex?.CanSpeak(name.Text) == true;

    internal void ValidateNamedSpeech(SpeechUtterance utterance)
    {
        if (utterance.Content?.Template is not { } template || HasRecording(utterance.Text)) return;
        var tree = template.Audio();
        if (tree.ContainsName) Check(tree);

        void Check(SpeechAudioNode node)
        {
            if (node.Key is null || HasRecording(node.Key, node.Name is not null)
                || (preparedOnly && node.SlotKey is { } slot && navigationRecordings.Contains(slot))) return;
            if (node.Children is { } children)
            {
                if (!preparedOnly && !node.ContainsName) return;
                foreach (var child in children) Check(child);
            }
            else if (preparedOnly || node.Name is { } name && !CanSpeakName(name))
                throw new SpeechUnavailableException(SpeechUnavailableReason.NameUnavailable,
                    "The named cue requires unavailable speech: " + node.Text);
        }
    }

    private bool HasRecording(string key, bool name = false) => Fixed.ContainsKey(key)
        && (!name || (Fixed as SpeechRecordingFiles)?.Composed.Contains(key) != true);

    public Task<string> SynthesizeAsync(string text, CancellationToken token) => worker.SynthesizeAsync(text, token);

    public Task<PreparedSpeechAudio> PrepareAsync(SpeechUtterance utterance, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateNamedSpeech(utterance);
        return worker is ISpeechPreparationSynthesizer service ? service.PrepareAsync(utterance, token) : Synthesize();

        async Task<PreparedSpeechAudio> Synthesize() =>
            new(await worker.SynthesizeAsync(utterance.Text, token).ConfigureAwait(false), utterance.Text,
                SpeechAudioSource.LocalSynthesis, LastCacheHit);
    }

    public async ValueTask DisposeAsync()
    {
        try { await worker.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            nameIndex?.Dispose();
            settings.MarkActive(null);
        }
    }
}
