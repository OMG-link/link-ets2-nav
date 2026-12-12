using LinkEts2Nav.Core;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace LinkEts2Nav.Runtime;

public interface ISpeechSynthesizer : IAsyncDisposable
{
    Task<string> SynthesizeAsync(string text, CancellationToken cancellationToken);
}
/// <summary>Worker-reported cache reuse; a miss may include local synthesis or fragment assembly.</summary>
public interface ISpeechSynthesisDiagnostics
{
    bool? LastCacheHit {get;}
}

public enum SpeechUnavailableReason { MissingRecording, MissingModel, UnreadableModel, Disabled, WorkerUnavailable, NameUnavailable }

internal sealed class SpeechUnavailableException(SpeechUnavailableReason reason, string message) : Exception(message)
{
    internal SpeechUnavailableReason Reason { get; } = reason;
}

/// <summary>One persistent child process keeps native inference out of the host and serializes requests.</summary>
public sealed class KokoroSpeechProcess(SpeechOptions options) : ISpeechPreparationSynthesizer,ISpeechSynthesisDiagnostics
{
    public bool? LastCacheHit {get;private set;}
    private Process? process;
    private Task? errorPump;
    private readonly Queue<string> errors = new();
    private long nextId;
    private bool hasResponded;

    private readonly SemaphoreSlim requests = new(1);

    public async Task<string> SynthesizeAsync(string text,CancellationToken cancellationToken)
        => (await SendAsync(new(text), false, cancellationToken).ConfigureAwait(false)).Audio!.File;

    public async Task<PreparedSpeechAudio> PrepareAsync(SpeechUtterance utterance, CancellationToken cancellationToken)
        => (await SendAsync(utterance, true, cancellationToken).ConfigureAwait(false)).Audio!;

    internal async Task<bool> CanSpeakNameAsync(PlaceSpeechValue name, CancellationToken cancellationToken)
        => (await SendAsync(new(name.Value), false, cancellationToken, name.GetType().Name).ConfigureAwait(false)).NameAvailable;

    private async Task<(PreparedSpeechAudio? Audio, bool NameAvailable)> SendAsync(SpeechUtterance utterance,
        bool structured, CancellationToken cancellationToken, string? nameKind = null)
    {
        await requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await ExchangeAsync(utterance, structured, cancellationToken, nameKind).ConfigureAwait(false); }
        finally { requests.Release(); }
    }

    private async Task<(PreparedSpeechAudio? Audio, bool NameAvailable)> ExchangeAsync(SpeechUtterance utterance,
        bool structured, CancellationToken cancellationToken, string? nameKind)
    {
        LastCacheHit=null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        bool completed=false;
        try
        {
            if (!File.Exists(options.WorkerPath))
                throw new SpeechUnavailableException(SpeechUnavailableReason.WorkerUnavailable, SpeechWorker.MissingMessage(options.WorkerPath));
            if (process is null || process.HasExited) await StartAsync().ConfigureAwait(false);
            string id = Interlocked.Increment(ref nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string? line;
            try
            {
                await process!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { id, text=utterance.Text, structured, content=utterance.Content,
                    nameKind }, JsonSerializerOptions.Web).AsMemory(), deadline.Token);
                await process.StandardInput.FlushAsync(deadline.Token);
                line = await process.StandardOutput.ReadLineAsync(deadline.Token);
            }
            catch (IOException pipeError) when (!hasResponded)
            {
                throw await StartupFailureAsync(pipeError.Message).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!hasResponded && !cancellationToken.IsCancellationRequested)
            {
                throw await StartupFailureAsync("Timed out waiting for the first response.").ConfigureAwait(false);
            }
            if (line is null && !hasResponded)
                throw await StartupFailureAsync("The speech worker did not return its first response.").ConfigureAwait(false);
            if (line is null || line.Length > 32768)
                throw new IOException("Speech worker closed its output. " + RecentErrors());
            using var response = JsonDocument.Parse(line);
            var root = response.RootElement;
            if (root.GetProperty("id").GetString() != id) throw new IOException("Speech worker response ID mismatch.");
            hasResponded = true;
            if (root.TryGetProperty("nameUnavailable", out var unavailable) && unavailable.ValueKind == JsonValueKind.True)
            {
                completed = true;
                string message = root.TryGetProperty("error", out var nameError) && nameError.ValueKind == JsonValueKind.String
                    ? nameError.GetString()! : "The place name is unavailable.";
                throw new SpeechUnavailableException(SpeechUnavailableReason.NameUnavailable, message);
            }
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            {
                if (options.PreparedSpeechOnly && root.TryGetProperty("preparedSpeechUnavailable", out var recording)
                    && recording.ValueKind == JsonValueKind.True)
                {
                    completed = true;
                    throw new SpeechUnavailableException(SpeechUnavailableReason.MissingRecording, "Prepared speech is required and the pack lacks the recording.");
                }
                if (root.TryGetProperty("missingModelResource", out var missing) && missing.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(missing.GetString()))
                {
                    completed = true;
                    bool unreadable = root.TryGetProperty("modelResourceUnreadable", out var flag) && flag.GetBoolean();
                    throw unreadable
                        ? new SpeechUnavailableException(SpeechUnavailableReason.UnreadableModel, $"Could not read local speech model file ({missing.GetString()}): {error.GetString()}")
                        : new SpeechUnavailableException(SpeechUnavailableReason.MissingModel, $"Local speech model file is missing or empty ({missing.GetString()}).");
                }
                throw new IOException(error.GetString());
            }
            if (nameKind is not null)
            {
                if (!root.TryGetProperty("nameAvailable", out var available) || available.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new IOException("The speech worker returned no name availability result.");
                completed = true;
                return (null, available.GetBoolean());
            }
            string path = Path.GetFullPath(root.GetProperty("path").GetString() ?? throw new IOException("No speech file."));
            if(root.TryGetProperty("cacheHit",out var hit)&&hit.ValueKind is JsonValueKind.True or JsonValueKind.False)
                LastCacheHit=hit.GetBoolean();
            string cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.CacheDirectory)) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(cacheRoot, comparison) || Path.GetExtension(path) != ".wav")
                throw new IOException("Speech worker returned a file outside its cache.");
            try { SpeechFiles.SpeechPackFormat.ValidateWave(path); }
            catch (InvalidDataException e) { throw new IOException("Speech worker returned invalid WAV audio.", e); }
            string spoken = root.TryGetProperty("spokenText",out var actual) && actual.ValueKind==JsonValueKind.String
                ? actual.GetString()! : utterance.Text;
            if(structured&&spoken!=utterance.Text&&spoken!=utterance.Content?.Names?.GenericText)
                throw new IOException("Speech worker returned wording outside the preparation request.");
            SpeechAudioSource source=SpeechAudioSource.LocalSynthesis;
            if(root.TryGetProperty("audioSource",out var audioSource) && audioSource.ValueKind!=JsonValueKind.Null
                && (!audioSource.TryGetInt32(out int value)||!Enum.IsDefined(source=(SpeechAudioSource)value)))
                throw new IOException("Speech worker returned an unknown audio source.");
            completed=true;
            return (new(path,spoken,source,LastCacheHit), false);
        }
        finally
        {
            if(!completed)Stop(process);
        }
    }

    private async Task StartAsync()
    {
        var start = SpeechWorker.CreateStartInfo(options.WorkerPath);
        if (options.PreparedSpeechOnly) start.ArgumentList.Add("--prepared-only");
        else
        {
            start.ArgumentList.Add("--model-dir");
            start.ArgumentList.Add(options.ModelDirectory!);
        }
        foreach (string argument in new[] { "--cache-dir", options.CacheDirectory, "--pack-dir", options.PackDirectory, "--voice", options.Voice, "--threads",
            options.Threads.ToString(System.Globalization.CultureInfo.InvariantCulture) }) start.ArgumentList.Add(argument);
        await DisposeAsync().ConfigureAwait(false);
        try { process = Process.Start(start) ?? throw new IOException("The operating system did not create a process."); }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new SpeechUnavailableException(SpeechUnavailableReason.WorkerUnavailable,
                SpeechWorker.StartFailureMessage(options.WorkerPath, error.Message));
        }
        hasResponded = false;
        lock (errors) errors.Clear();
        var started = process;
        errorPump = Task.Run(async () =>
        {
            try
            {
                while (await started.StandardError.ReadLineAsync() is { } line)
                {
                    lock (errors)
                    {
                        errors.Enqueue(line.Length > 1024 ? line[..1024] : line);
                        while (errors.Count > 8) errors.Dequeue();
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        });
    }

    private async Task<SpeechUnavailableException> StartupFailureAsync(string message)
    {
        if (errorPump is not null)
        {
            try { await errorPump.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        if (process is { HasExited: true }) message += $" Exit code {process.ExitCode}.";
        string errors = RecentErrors();
        if (errors.Length > 0) message += " " + errors;
        return new(SpeechUnavailableReason.WorkerUnavailable, SpeechWorker.StartFailureMessage(options.WorkerPath, message));
    }

    private string RecentErrors() { lock (errors) return string.Join(" | ", errors); }
    private static void Stop(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        using var stopped=process;
        var pump=errorPump;
        process=null;errorPump=null;
        if(stopped is null)return;
        using var input=stopped.StandardInput;
        using var output=stopped.StandardOutput;
        using var error=stopped.StandardError;
        Stop(stopped);
        try { await stopped.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { }
        if(pump is not null)
        {
            try { await pump.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { }
        }
    }
}
