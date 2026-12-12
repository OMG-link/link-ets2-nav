using System.Text.Json;
using System.Text.Json.Nodes;
using LinkEts2Nav.Runtime.SpeechFiles;

namespace LinkEts2Nav.Runtime;

public sealed record SpeechPackSelection(string Directory,
    IReadOnlyDictionary<string,string> Fixed,IReadOnlyDictionary<string,string> Names)
{
    internal SpeechPackResources? Resources { get; init; }
}
public sealed record SpeechPackSettingView(string ConfiguredDirectory,string ResolvedDirectory,string? ActiveDirectory);
internal sealed record AppliedSpeechPack(string SourceDirectory, string SnapshotId);

/// <summary>Tracks the requested source and the last successfully applied snapshot.</summary>
public sealed class SpeechPackSettings(string hostDirectory)
{
    public static SpeechPackSettings Current {get;}=new(AppContext.BaseDirectory);
    private const string DefaultDirectory="Assets/LinkEts2Nav/SpeechPack";
    private readonly object applicationGate = new();
    private SpeechPackSelection? pending;
    private string? active;
    internal string ResourceCache => Path.Combine(hostDirectory,"Cache","LinkEts2Nav","SpeechResources");
    private string ConfigFile=>Path.Combine(hostDirectory,"Settings","LinkEts2Nav.Speech.json");
    internal string? ActiveDirectory => Volatile.Read(ref active);
    internal SpeechPackSelection? Pending => Volatile.Read(ref pending);
    public void MarkActive(string? directory)=>Volatile.Write(ref active,directory);
    public SpeechPackSettingView Read()
    {
        string path=ReadDocument().Node["packDirectory"]?.GetValue<string>()??DefaultDirectory;
        return new(path,ResolveDirectory(path),ActiveDirectory);
    }

    private string ResolveDirectory(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, hostDirectory));

    public async Task<SpeechPackSelection> SaveAsync(string directory, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || directory.Any(char.IsControl))
            throw new ArgumentException("A prepared speech pack directory is required.");
        directory = directory.Trim();
        string resolved = ResolveDirectory(directory);
        var (validated, resources) = await Task.Run(() => SpeechPackResources.Capture(resolved, ResourceCache, token), token);
        lock (applicationGate)
        {
            var original = ReadDocument();
            original.Node["packDirectory"] = directory;
            original.Node["selectedPack"] = JsonSerializer.SerializeToNode(new AppliedSpeechPack(resolved, resources.Id!));
            WriteDocument(original, token);
            var selection = new SpeechPackSelection(resolved, validated.Fixed, validated.Names) { Resources = resources };
            Volatile.Write(ref pending, selection);
            return selection;
        }
    }

    internal (string Source, SpeechPackResources Resources, bool Restored) Recover(
        string configuredDirectory, Action<string>? log)
    {
        string source = ResolveDirectory(configuredDirectory);
        try
        {
            var node = ReadDocument().Node;
            var selected = ReadRecord(node, "selectedPack");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (selected is not null && string.Equals(source, ResolveDirectory(selected.SourceDirectory), comparison))
            {
                try { return (source, SpeechPackResources.LoadSelection(source, ResourceCache, selected.SnapshotId, default), false); }
                catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
                {
                    log?.Invoke($"Could not use the selected speech snapshot {selected.SnapshotId}: {error.Message}");
                    var previous = ReadRecord(node, "appliedPack");
                    if (previous is not null && string.Equals(source, ResolveDirectory(previous.SourceDirectory), comparison))
                        try { return (source, SpeechPackResources.Load(ResourceCache, previous.SnapshotId), true); }
                        catch (Exception previousError) when (SpeechPackFormat.IsReadFailure(previousError))
                        { log?.Invoke($"Could not restore the last applied speech snapshot {previous.SnapshotId}: {previousError.Message}"); }
                    return (source, SpeechPackResources.Empty(ResourceCache), false);
                }
            }
            var applied = ReadRecord(node, "appliedPack");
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

    private static AppliedSpeechPack? ReadRecord(JsonObject node, string key)
    {
        if (!node.TryGetPropertyValue(key, out var applied)) return null;
        var record = applied?.Deserialize<AppliedSpeechPack>();
        if (record is not { SourceDirectory.Length: > 0, SnapshotId.Length: > 0 } ||
            string.IsNullOrWhiteSpace(record.SourceDirectory))
            throw new InvalidDataException("The applied speech pack record is invalid.");
        return record;
    }

    internal void RecordStartup(string source, SpeechPackResources resources)
    {
        lock (applicationGate)
        {
            var original = ReadDocument();
            var record = new AppliedSpeechPack(ResolveDirectory(source), resources.Id ??
                throw new InvalidOperationException("A validated speech snapshot is required."));
            original.Node["appliedPack"] = JsonSerializer.SerializeToNode(record);
            var selected = ReadRecord(original.Node, "selectedPack");
            if (selected is not null && string.Equals(selected.SourceDirectory, source,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && selected.SnapshotId.Split('-')[0] == record.SnapshotId.Split('-')[0])
                original.Node.Remove("selectedPack");
            WriteDocument(original, default);
        }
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
