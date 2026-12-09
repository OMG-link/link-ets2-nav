using System.Text.Json;
using System.Text.Json.Nodes;
using LinkEts2Nav.Runtime.SpeechFiles;

namespace LinkEts2Nav.Runtime;

public sealed record SpeechPackSelection(long Revision,string Directory,
    IReadOnlyDictionary<string,string> Fixed,IReadOnlyDictionary<string,string> Names)
{
    internal SpeechPackResources? Resources { get; init; }
    internal string? ConfiguredDirectory { get; init; }
    internal CancellationToken Token { get; init; }
    internal TaskCompletionSource<Exception?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
public sealed record SpeechPackSettingView(string ConfiguredDirectory,string ResolvedDirectory,string? ActiveDirectory);
internal sealed record AppliedSpeechPack(string SourceDirectory, string SnapshotId);

/// <summary>Tracks the requested source and the last successfully applied snapshot.</summary>
public sealed class SpeechPackSettings(string hostDirectory)
{
    public static SpeechPackSettings Current {get;}=new(AppContext.BaseDirectory);
    private const string DefaultDirectory="Assets/LinkEts2Nav/SpeechPack";
    private readonly object applicationGate = new();
    private bool runtimeAttached;
    private SpeechPackSelection? pending;
    private string? active;
    private long revision;
    internal string ResourceCache => Path.Combine(hostDirectory,"Cache","LinkEts2Nav","SpeechResources");
    private string ConfigFile=>Path.Combine(hostDirectory,"Settings","LinkEts2Nav.Speech.json");
    public SpeechPackSelection? Pending=>Volatile.Read(ref pending);
    internal string? ActiveDirectory => Volatile.Read(ref active);
    public void MarkActive(string? directory)=>Volatile.Write(ref active,directory);
    public SpeechPackSettingView Read()
    {
        string path=ReadDocument().Node["packDirectory"]?.GetValue<string>()??DefaultDirectory;
        return new(path,ResolveDirectory(path),ActiveDirectory);
    }

    private string ResolveDirectory(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, hostDirectory));

    public Task<SpeechPackSelection> SaveAsync(string directory,CancellationToken token=default)
        => SaveAsync(directory, waitForApplication: false, token);

    internal Task<SpeechPackSelection> SelectAsync(string directory,CancellationToken token=default)
        => SaveAsync(directory, waitForApplication: true, token);

    private async Task<SpeechPackSelection> SaveAsync(string directory, bool waitForApplication, CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(directory)||directory.Any(char.IsControl))throw new ArgumentException("A prepared speech pack directory is required.");
        directory=directory.Trim();
        string resolved=ResolveDirectory(directory);
        // Full checks run away from the UI dispatcher, before touching the old settings.
        var (validated,resources)=await Task.Run(()=>SpeechPackResources.Capture(resolved,ResourceCache,token),token);
        SpeechPackSelection selection;
        lock (applicationGate)
        {
            token.ThrowIfCancellationRequested();
            selection = new(++revision, resolved, validated.Fixed, validated.Names)
            { Resources = resources, ConfiguredDirectory = directory, Token = token };
            if (!waitForApplication)
            {
                var original = ReadDocument();
                original.Node["packDirectory"] = directory;
                WriteDocument(original, token);
            }
            else if (!runtimeAttached)
            {
                // With no playback session, there is no live worker to replace.
                WriteApplied(resolved, resources, directory, token);
                selection.Completion.SetResult(null);
            }
            pending?.Completion.TrySetResult(new IOException("A newer speech pack selection superseded this one."));
            Volatile.Write(ref pending,selection);
        }
        if (waitForApplication && await selection.Completion.Task is {} error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return selection;
    }

    internal long AttachRuntime()
    {
        lock (applicationGate)
        {
            runtimeAttached = true;
            return pending?.Revision ?? 0;
        }
    }

    internal void DetachRuntime()
    {
        lock (applicationGate)
        {
            runtimeAttached = false;
            pending?.Completion.TrySetResult(new OperationCanceledException("Navigation stopped; speech pack selection was cancelled."));
            MarkActive(null);
        }
    }

    internal (string Source, SpeechPackResources Resources, bool Restored) Recover(
        string configuredDirectory, Action<string>? log)
    {
        string source = ResolveDirectory(configuredDirectory);
        try
        {
            var applied = ReadApplied();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (applied is not null && string.Equals(source, ResolveDirectory(applied.SourceDirectory), comparison))
            {
                try { return (source, SpeechPackResources.Load(ResourceCache, applied.SnapshotId), true); }
                catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
                { log?.Invoke($"Could not restore the last applied speech snapshot {applied.SnapshotId}: {error.Message}"); }
            }
        }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error) || error is ArgumentException)
        { log?.Invoke($"Could not read the applied speech pack record {ConfigFile}: {error.Message}"); }

        try { return (source, SpeechPackResources.Capture(source, ResourceCache).Snapshot, false); }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
        {
            log?.Invoke($"Could not restore the speech pack from its source directory {source}: {error.Message}");
            return (source, SpeechPackResources.Empty(ResourceCache), false);
        }
    }

    private AppliedSpeechPack? ReadApplied()
    {
        var node = ReadDocument().Node;
        if (!node.TryGetPropertyValue("appliedPack", out var applied)) return null;
        var record = applied?.Deserialize<AppliedSpeechPack>();
        if (record is not { SourceDirectory.Length: > 0, SnapshotId.Length: > 0 } ||
            string.IsNullOrWhiteSpace(record.SourceDirectory))
            throw new InvalidDataException("The applied speech pack record is invalid.");
        return record;
    }

    internal void RecordStartup(string source, SpeechPackResources resources)
    {
        lock (applicationGate) WriteApplied(source, resources, null, default);
    }

    internal void Commit(SpeechPackSelection selection, SpeechPackResources resources, CancellationToken token, Action install)
    {
        lock (applicationGate)
        {
            if (!ReferenceEquals(pending, selection)) throw new IOException("A newer speech pack selection superseded this one.");
            WriteApplied(selection.Directory, resources, selection.ConfiguredDirectory, token);
            install();
            MarkActive(selection.Directory);
            selection.Completion.TrySetResult(null);
        }
    }

    private void WriteApplied(string source, SpeechPackResources resources, string? configured, CancellationToken token)
    {
        var record = new AppliedSpeechPack(ResolveDirectory(source), resources.Id ??
            throw new InvalidOperationException("A validated speech snapshot is required."));
        var original = ReadDocument();
        original.Node["appliedPack"] = JsonSerializer.SerializeToNode(record);
        if (configured is not null) original.Node["packDirectory"] = configured;
        WriteDocument(original, token);
    }

    private void WriteDocument((JsonObject Node, string? Text) original, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        original.Node.Remove("workerPath");
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
        string temporary = ConfigFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, original.Node, new JsonSerializerOptions { WriteIndented = true });
                if (file.Length > 65536) throw new InvalidDataException("The speech configuration file is too large.");
                file.Flush(flushToDisk: true);
            }
            string? current = ReadConfigurationText();
            if (current != original.Text) throw new IOException("The speech configuration changed concurrently. Save again.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, ConfigFile, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private (JsonObject Node,string? Text) ReadDocument()
    {
        string? text = ReadConfigurationText();
        if (text is null) return (new(), null);
        return(JsonNode.Parse(text) as JsonObject??throw new InvalidDataException("The speech configuration format is invalid."),text);
    }

    private string? ReadConfigurationText()
    {
        FileStream file;
        try { file = new(ConfigFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using (file)
        {
            if (file.Length > 65536) throw new InvalidDataException("The speech configuration file is too large.");
            using var reader = new StreamReader(file);
            return reader.ReadToEnd();
        }
    }
}
