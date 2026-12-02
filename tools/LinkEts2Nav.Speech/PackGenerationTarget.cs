using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

/// <summary>One verified view of the selected directory, shared by planning and generation.</summary>
internal sealed class PackGenerationTarget
{
    private static readonly string[] Parts = ["", "CityNames", "Navigation", "Journey"];
    private const string Manifest = "manifest.json", Provenance = "context-provenance.json";
    internal const string UnknownPrompt = "目标目录中存在无法识别的旧数据，是否覆盖？";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly Dictionary<string, PackManifest> manifests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ContextClipProvenance> clips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PackEntry> whole = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PackEntry> navigation = new(StringComparer.Ordinal);
    private readonly HashSet<string> owned = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private string directory;
    private string? originalDirectory;

    internal string DirectoryPath => directory;
    internal bool HasPack { get; private set; }
    internal bool HasUnknown { get; private set; }
    internal static PackGenerationTarget Empty() => new("");
    private PackGenerationTarget(string directory) => this.directory = directory;

    internal static string Resolve(GenerationJob job, string profile)
    {
        string host = Path.GetFullPath(job.HostDirectory);
        string directory = string.IsNullOrWhiteSpace(job.OutputDirectory)
            ? Path.Combine(host, "SpeechPacks", "LinkEts2Nav", SpeechPack.Hash(System.Text.Encoding.UTF8.GetBytes(profile)))
            : Path.GetFullPath(job.OutputDirectory.Trim(), host);
        directory = Path.TrimEndingDirectorySeparator(directory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Path.GetDirectoryName(directory) is null || host.Equals(directory, comparison) ||
            host.StartsWith(directory + Path.DirectorySeparatorChar, comparison)) throw new PackGenerationException("occupied");
        CheckParents(directory);
        return directory;
    }

    internal static PackGenerationTarget Read(string directory, CancellationToken token)
    {
        var target = new PackGenerationTarget(directory);
        if (File.Exists(directory)) throw new PackGenerationException("occupied");
        CheckParents(directory);
        if (!Directory.Exists(directory)) return target;
        target.ReadProvenance(token);
        foreach (string part in Parts) target.ReadPart(part, token);
        if (target.clips.Keys.Except(target.Entries("Navigation")
                .Where(entry => HasCutProof(entry.Text)).Select(entry => entry.Text)).Any())
            target.HasUnknown = true;
        return target;
    }

    private IEnumerable<PackEntry> Entries(string part) => manifests.TryGetValue(part, out var pack) ? pack.Entries : [];

    private void ReadProvenance(CancellationToken token)
    {
        if (!Own(Provenance)) return;
        try
        {
            using var reader = File.OpenRead(Path.Combine(directory, Provenance));
            using var json = JsonDocument.Parse(reader);
            foreach (var item in json.RootElement.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var clip = item.Deserialize<ContextClipProvenance>();
                    if (clip is null || string.IsNullOrWhiteSpace(clip.Key) || !clips.TryAdd(clip.Key, clip))
                        HasUnknown = true;
                }
                catch (JsonException) { HasUnknown = true; }
            }
        }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { HasUnknown = true; }
    }

    private bool Own(string relative)
    {
        string path = Path.Combine(directory, relative);
        if (!Path.Exists(path)) return false;
        CheckLink(new FileInfo(path));
        // Directories at reserved file names are user files. Refuse to replace them.
        if (Directory.Exists(path)) throw new PackGenerationException("occupied");
        owned.Add(relative);
        HasPack = true;
        return true;
    }

    private void ReadPart(string part, CancellationToken token)
    {
        string folder = Path.Combine(directory, part);
        if (!Directory.Exists(folder)) return;
        CheckLink(new DirectoryInfo(folder));
        string relative = Path.Combine(part, Manifest);
        bool exists = Own(relative);
        // Recognize unreferenced audio only by the pack's reserved content-addressed filename format.
        var audio = Directory.EnumerateFiles(folder, "*.wav").Select(Path.GetFileName)
            .Where(name => name is { Length: 68 } && name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) &&
                name.AsSpan(0, 64).ToArray().All(char.IsAsciiHexDigit)).ToArray();
        foreach (string? file in audio) Own(Path.Combine(part, file!));
        if (!exists)
        {
            HasUnknown |= audio.Length != 0;
            return;
        }
        try
        {
            using var reader = File.OpenRead(Path.Combine(directory, relative));
            bool names = part == "CityNames";
            if (!names || reader.Length <= SpeechPackFormat.MaximumNameManifestBytes)
            {
                // Even a rejected manifest can explicitly identify obsolete audio that it owns.
                using var json = JsonDocument.Parse(reader);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("Entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                    foreach (var item in entries.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("File", out var member) &&
                            member.ValueKind == JsonValueKind.String && member.GetString() is { } file &&
                            file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) &&
                            file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                            Own(Path.Combine(part, file));
                    }
                reader.Position = 0;
            }
            var pack = SpeechPackFormat.ReadManifest(reader, names ? SpeechPackFormat.MaximumNameEntries : null,
                names ? SpeechPackFormat.MaximumNameManifestBytes : null, token, () => HasUnknown = true);
            var valid = new List<PackEntry>();
            foreach (var entry in pack.Entries)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    CheckLink(new FileInfo(SpeechPackFormat.EntryPath(folder, entry)));
                    if (part == "Navigation" && HasCutProof(entry.Text))
                    {
                        var samples = SpeechPackFormat.ReadEntry(folder, entry);
                        string? origin = entry.VoiceProfile ?? pack.ApiProfile;
                        if (!clips.TryGetValue(entry.Text, out var clip) ||
                            (clip.Profile is not null && clip.Profile != origin) ||
                            (origin == pack.ApiProfile && (clip.Model != pack.Model || clip.Voice != pack.Voice)) ||
                            !ValidClip(entry, clip, samples.Length / 2))
                            throw new InvalidDataException("Invalid fragment provenance.");
                        clips[entry.Text] = clip with { Profile = origin, WavSha256 = entry.Sha256 };
                    }
                    else SpeechPackFormat.ValidateEntry(folder, entry);
                    valid.Add(entry);
                }
                catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { HasUnknown = true; }
            }
            HasUnknown |= audio.Length != valid.Count;
            if (valid.Count != 0) manifests.Add(part, pack with { Entries = valid.ToArray() });
            var index = part switch { "" => whole, "Navigation" => navigation, _ => null };
            if (index is not null)
                foreach (var entry in valid) index.Add(entry.Text, entry);
        }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { HasUnknown = true; }
    }

    internal static bool HasCutProof(string key) =>
        key.StartsWith(SpeechFragment.KeyPrefix, StringComparison.Ordinal) || TemplateSpeechJobs.IsCut(key);

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static bool ValidClip(PackEntry entry, ContextClipProvenance clip, int samples) =>
        !entry.Composed && !entry.ExactOnly && entry.VoiceProfile != "" &&
        !string.IsNullOrWhiteSpace(clip.Model) && !string.IsNullOrWhiteSpace(clip.Voice) &&
        Hash(clip.RecordingPlanId) && Hash(clip.SourcePcmSha256) &&
        (clip.WavSha256 is null || string.Equals(clip.WavSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase)) &&
        clip.Slice is { Method: "qwen-word-timestamps", StartSample: >= 0 } cut &&
        cut.EndSample > cut.StartSample && cut.EndSample <= clip.SourceSamples && cut.EndSample - cut.StartSample == samples &&
        clip.Fragment is { CarrierText.Length: > 0 and <= 2048, Text.Length: > 0, StartChar: >= 0, FilledWords: not null } fragment &&
        fragment.EndChar > fragment.StartChar && fragment.EndChar <= fragment.CarrierText.Length &&
        (fragment.StartChar > 0 || fragment.EndChar < fragment.CarrierText.Length) &&
        fragment.CarrierText[fragment.StartChar..fragment.EndChar] == fragment.Text &&
        fragment.FilledWords.All(word => !string.IsNullOrWhiteSpace(word) && fragment.CarrierText.Contains(word, StringComparison.Ordinal)) &&
        entry.Text.EndsWith("/" + fragment.Text, StringComparison.Ordinal);

    internal void Prepare(string stage, bool reuse, CancellationToken token)
    {
        if (!reuse)
        {
            manifests.Clear();
            clips.Clear();
            whole.Clear();
            navigation.Clear();
        }
        originalDirectory = directory;
        foreach (var (part, manifest) in manifests)
        {
            string destination = Path.Combine(stage, part);
            Directory.CreateDirectory(destination);
            foreach (var entry in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                File.Copy(Path.Combine(directory, part, entry.File), Path.Combine(destination, entry.File));
                SpeechPackFormat.ValidateEntry(destination, entry);
            }
        }
        directory = stage;
    }

    private void Copy(DirectoryInfo source, string part, string stage, CancellationToken token)
    {
        foreach (var item in source.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.Combine(part, item.Name);
            if (owned.Contains(relative)) continue;
            CheckLink(item);
            if (item is DirectoryInfo child)
            {
                Copy(child, relative, stage, token);
                if (!Parts.Contains(relative, StringComparer.OrdinalIgnoreCase) || !child.EnumerateFileSystemInfos().Any())
                    Directory.CreateDirectory(Path.Combine(stage, relative));
            }
            else
            {
                string destination = Path.Combine(stage, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(item.FullName, destination);
            }
        }
    }

    private static void CheckParents(string directory)
    {
        // A junction anywhere above the destination would redirect the directory replacement.
        for (DirectoryInfo? parent = new(directory); parent is not null; parent = parent.Parent)
            CheckLink(parent);
    }

    private static void CheckLink(FileSystemInfo info)
    {
        if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0) throw new PackGenerationException("link");
    }

    internal bool HasWhole(string text) => whole.ContainsKey(text);
    internal bool IsComposed(string text) => whole[text].Composed;
    internal ContextClipProvenance? ClipProof(string key, string text) =>
        clips.TryGetValue(key, out var clip) && clip.Fragment?.Text == text && navigation.ContainsKey(key) ? clip : null;
    internal bool HasClip(string key, string text) => ClipProof(key, text) is not null;

    internal void Complete(string generated, string model, string voice, string profile, CancellationToken token)
    {
        if (Directory.Exists(originalDirectory)) Copy(new(originalDirectory!), "", directory, token);
        var proofPath = Path.Combine(generated, Provenance);
        var newClips = File.Exists(proofPath)
            ? JsonSerializer.Deserialize<ContextClipProvenance[]>(File.ReadAllText(proofPath))! : [];
        var proofs = newClips.ToDictionary(clip => clip.Key, StringComparer.Ordinal);
        foreach (string part in Parts)
        {
            token.ThrowIfCancellationRequested();
            string output = Path.Combine(directory, part);
            string produced = Path.Combine(generated, part);
            string outputManifest = Path.Combine(output, Manifest);
            var previous = manifests.GetValueOrDefault(part);
            if (File.Exists(Path.Combine(produced, Manifest)))
            {
                var next = SpeechPackFormat.ReadManifest(Path.Combine(produced, Manifest), token: token);
                var entries = (previous?.Entries ?? []).ToDictionary(entry => entry.Text, StringComparer.Ordinal);
                Directory.CreateDirectory(output);
                foreach (var entry in next.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    File.Copy(Path.Combine(produced, entry.File), Path.Combine(output, entry.File), overwrite: true);
                    entries[entry.Text] = previous is null || previous.ApiProfile == profile
                        ? entry : entry with { VoiceProfile = profile };
                    if (part == "Navigation" && proofs.TryGetValue(entry.Text, out var clip))
                        clips[entry.Text] = clip with { Profile = profile, WavSha256 = entry.Sha256 };
                }
                previous = (previous ?? new(1, model, voice, []) { ApiProfile = profile }) with
                    { Entries = entries.Values.ToArray() };
            }
            if (previous is not null) File.WriteAllText(outputManifest, JsonSerializer.Serialize(previous, Json));
        }
        var clipKeys = Entries("Navigation").Where(entry => HasCutProof(entry.Text))
            .Select(entry => entry.Text).Concat(proofs.Keys).ToHashSet(StringComparer.Ordinal);
        var retainedProofs = clips.Values.Where(clip => clipKeys.Contains(clip.Key)).ToArray();
        if (retainedProofs.Length > 0)
            File.WriteAllText(Path.Combine(directory, Provenance), JsonSerializer.Serialize(retainedProofs, Json));
        var checkedPack = Read(directory, token);
        if (!checkedPack.manifests.Values.Any(pack => pack.Entries.Length > 0) || checkedPack.HasUnknown)
            throw new InvalidDataException("Generated speech pack failed validation.");
    }
}
