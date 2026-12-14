using ETS2LA.Audio;
using ETS2LA.Logging;

namespace LinkEts2Nav.Runtime;

/// <summary>Lazily queues a local custom file or the host's bundled warning sound.</summary>
public sealed class Ets2LaWarningAnnouncer
{
    private readonly Action play;
    private readonly Func<string?> audioFile;
    private readonly Action<string> playFile;
    private readonly Action<string> info;
    private readonly CancellationToken cancellationToken;

    public Ets2LaWarningAnnouncer(Action? play = null, Func<string?>? audioFile = null,
        Action<string>? playFile = null, Action<string>? info = null, Action<string>? warning = null,
        CancellationToken cancellationToken = default)
    {
        this.play = play ?? (() => AudioHandler.Current.Play(DefaultAudio.PreAlert));
        this.audioFile = audioFile ?? (() => WarningAudioOptions.LoadFilePath(AppContext.BaseDirectory));
        this.playFile = playFile ?? (path => AudioHandler.Current.Queue(path));
        this.info = info ?? (message => Logger.Info(Escape(message)));
        this.cancellationToken = cancellationToken;
    }

    private static string Escape(string text) => "[[LinkEts2Nav]] " + text.Replace("[", "[[").Replace("]", "]]");

    /// <summary>True means submitted, not played. False means cancellation; configuration and submission failures propagate.</summary>
    public bool TryPlay()
    {
        if (cancellationToken.IsCancellationRequested) return false;
        try
        {
            string? file = audioFile();
            if (file is not null)
            {
                if (!File.Exists(file)) throw new FileNotFoundException("Configured warning audio file is missing.", file);
                cancellationToken.ThrowIfCancellationRequested();
                playFile(file);
                info("Custom warning audio submitted for playback: " + file);
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                play();
                info("Built-in warning tone submitted for playback.");
            }
            return true;
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested && error.CancellationToken == cancellationToken)
        { return false; }
    }
}
