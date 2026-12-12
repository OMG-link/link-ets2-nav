using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using LinkEts2Nav.Runtime.SpeechFiles;

namespace LinkEts2Nav.Runtime;

/// <summary>A validated snapshot shared by direct playback and the worker.</summary>
internal sealed record SpeechPackResources(string Directory, string? Id,
    IReadOnlyDictionary<string,string> Fixed, IReadOnlyDictionary<string,string> Names)
{
    internal IReadOnlySet<string> Navigation { get; init; } = FrozenSet<string>.Empty;
    private static readonly string[] Parts = ["", "CityNames", "Navigation", "Journey"];

    internal static SpeechPackResources Empty(string cache) => new(Path.Combine(cache, "empty-" + Guid.NewGuid().ToString("N")),
        null, FrozenDictionary<string,string>.Empty, FrozenDictionary<string,string>.Empty);

    internal static SpeechPackResources ValidateSource(string directory, CancellationToken token)
        => Read(directory, null, token).Resources;

    internal static (SpeechPackResources Source, SpeechPackResources Snapshot) Capture(
        string directory, string cache, CancellationToken token = default)
        => Capture(directory, cache, token, expectedDigest: null);

    private static (SpeechPackResources Source, SpeechPackResources Snapshot) Capture(
        string directory, string cache, CancellationToken token, string? expectedDigest)
    {
        var (source, manifests) = Read(directory, null, token);
        string digest = source.Id!;
        if (expectedDigest is not null && digest != expectedDigest)
            throw new InvalidDataException($"The source speech pack changed after selection: {directory}");
        System.IO.Directory.CreateDirectory(cache);
        if (FindSnapshot(cache, digest, token) is { } existing) return (source, existing);

        string stage = Path.Combine(cache, "new-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var (part, data, manifest) in manifests)
            {
                token.ThrowIfCancellationRequested();
                string destination = Path.Combine(stage, part);
                System.IO.Directory.CreateDirectory(destination);
                File.WriteAllBytes(Path.Combine(destination, "manifest.json"), data);
                foreach (var entry in manifest.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    File.Copy(SpeechPackFormat.EntryPath(Path.Combine(directory, part), entry), Path.Combine(destination, entry.File));
                }
            }

            var (verified, _) = Read(stage, digest, token);
            string id = digest;
            string destinationDirectory = Path.Combine(cache, id);
            token.ThrowIfCancellationRequested();
            try { System.IO.Directory.Move(stage, destinationDirectory); }
            catch (IOException) when (System.IO.Directory.Exists(destinationDirectory) || File.Exists(destinationDirectory))
            {
                // Existing readers retain their original paths, including when the old snapshot is damaged.
                id = digest + "-" + Guid.NewGuid().ToString("N");
                destinationDirectory = Path.Combine(cache, id);
                token.ThrowIfCancellationRequested();
                System.IO.Directory.Move(stage, destinationDirectory);
            }
            return (source, new(destinationDirectory, id, Rebase(verified.Fixed, destinationDirectory),
                Rebase(verified.Names, Path.Combine(destinationDirectory, "CityNames"))) { Navigation = verified.Navigation });
        }
        finally
        {
            if (System.IO.Directory.Exists(stage)) System.IO.Directory.Delete(stage, recursive: true);
        }
    }

    internal static SpeechPackResources Load(string cache, string id, CancellationToken token = default)
    {
        string digest = ContentId(id);
        var (resources, _) = Read(Path.Combine(cache, id), digest, token);
        return resources with { Id = id };
    }

    internal static SpeechPackResources LoadSelection(string source, string cache, string id, CancellationToken token)
    {
        try { return Load(cache, id, token); }
        catch (Exception snapshotError) when (SpeechPackFormat.IsReadFailure(snapshotError))
        {
            try
            {
                string digest = ContentId(id);
                return FindSnapshot(cache, digest, token, id) ?? Capture(source, cache, token, digest).Snapshot;
            }
            catch (Exception rebuildError) when (SpeechPackFormat.IsReadFailure(rebuildError))
            {
                throw new InvalidDataException(
                    $"Could not rebuild the selected speech snapshot. Snapshot: {snapshotError.Message} Rebuild: {rebuildError.Message}",
                    rebuildError);
            }
        }
    }

    private static SpeechPackResources? FindSnapshot(string cache, string digest, CancellationToken token, string? excludedId = null)
    {
        if (!System.IO.Directory.Exists(cache)) return null;
        foreach (string candidate in System.IO.Directory.EnumerateDirectories(cache, digest + "*"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string id = Path.GetFileName(candidate);
                if (id != excludedId && ContentId(id) == digest) return Load(cache, id, token);
            }
            catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { }
        }
        return null;
    }

    private static string ContentId(string id)
    {
        if (id.Length is not (64 or 97) || id.Take(64).Any(c => !Uri.IsHexDigit(c)) ||
            (id.Length == 97 && (id[64] != '-' || !Guid.TryParseExact(id[65..], "N", out _))))
            throw new InvalidDataException($"Invalid speech snapshot ID: {id}");
        return id[..64];
    }

    private static IReadOnlyDictionary<string,string> Rebase(IReadOnlyDictionary<string,string> files, string directory)
    {
        var paths = files.ToFrozenDictionary(pair => pair.Key, pair => Path.Combine(directory, Path.GetFileName(pair.Value)), StringComparer.Ordinal);
        return files is SpeechRecordingFiles recordings ? new SpeechRecordingFiles(paths, recordings.Composed) : paths;
    }

    private static (SpeechPackResources Resources, List<(string Part, byte[] Data, PackManifest Manifest)> Manifests)
        Read(string directory, string? expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!System.IO.Directory.Exists(directory)) throw new DirectoryNotFoundException($"Speech pack directory does not exist: {directory}");
        var manifests = new List<(string Part, byte[] Data, PackManifest Manifest)>();
        foreach (string part in Parts)
        {
            token.ThrowIfCancellationRequested();
            string file = Path.Combine(directory, part, "manifest.json");
            bool names = part == "CityNames";
            FileStream input;
            try { input = File.OpenRead(file); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            using (input)
            {
                try
                {
                    int? maxBytes = names ? SpeechPackFormat.MaximumNameManifestBytes : null;
                    if (input.Length > maxBytes) throw new InvalidDataException("The speech pack manifest is too large.");
                    using var bytes = new MemoryStream();
                    input.CopyTo(bytes);
                    bytes.Position = 0;
                    var manifest = SpeechPackFormat.ReadManifest(bytes,
                        names ? SpeechPackFormat.MaximumNameEntries : null, maxBytes, token);
                    manifests.Add((part, bytes.ToArray(), manifest));
                }
                catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
                { throw new InvalidDataException($"{file}: {error.Message}", error); }
            }
        }

        string identity = string.Join("-", manifests.Select(m => m.Part + Convert.ToHexString(SHA256.HashData(m.Data))));
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        if (expected is not null && digest != expected)
            throw new InvalidDataException($"Speech snapshot manifests or contents do not match its ID: {directory}");
        if (!manifests.Any(m => m.Manifest.Entries.Length > 0))
            throw new InvalidDataException($"No usable speech pack manifest in directory: {directory}");

        IReadOnlyDictionary<string,string> fixedFiles = FrozenDictionary<string,string>.Empty;
        var namesFiles = FrozenDictionary<string,string>.Empty;
        foreach (var (part, _, manifest) in manifests)
        {
            string location = Path.Combine(directory, part);
            foreach (var entry in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                try { SpeechPackFormat.ValidateEntry(location, entry); }
                catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
                { throw new InvalidDataException($"{location} / {entry.File}: {error.Message}", error); }
            }
            if (part == "") fixedFiles = new SpeechRecordingFiles(
                manifest.Entries.ToFrozenDictionary(e => e.Text, e => Path.Combine(location, e.File), StringComparer.Ordinal),
                manifest.Entries.Where(e => e.Composed).Select(e => e.Text).ToFrozenSet(StringComparer.Ordinal));
            if (part == "CityNames") namesFiles = manifest.Entries.ToFrozenDictionary(e => e.Text, e => Path.Combine(location, e.File), StringComparer.Ordinal);
        }
        var navigation = manifests.Where(entry => entry.Part == "Navigation")
            .SelectMany(entry => entry.Manifest.Entries).Where(entry => !entry.Composed)
            .Select(entry => entry.Text).ToFrozenSet(StringComparer.Ordinal);
        return (new(directory, digest, fixedFiles, namesFiles) { Navigation = navigation }, manifests);
    }
}
