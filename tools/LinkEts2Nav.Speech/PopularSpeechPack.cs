using System.Text.Json;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

internal sealed class PackGenerationException(string code) : Exception { public string Code { get; } = code; }

internal static class PopularSpeechPack
{
    public static async Task<int> RunWorkerAsync()
    {
        using var stop = new CancellationTokenSource();
        static void Send(GenerationReply reply) { Console.WriteLine(JsonSerializer.Serialize(reply)); Console.Out.Flush(); }
        var status = new GenerationReply("progress");
        try
        {
            var line = await Console.In.ReadLineAsync();
            var job = JsonSerializer.Deserialize<GenerationJob>(line ?? "") ?? throw new PackGenerationException("request");
            // The parent holds stdin open for this job. EOF also stops requests if the host exits.
            _ = Task.Run(() => { try { Console.In.ReadLine(); } finally { try { stop.Cancel(); } catch (ObjectDisposedException) { } } });
            status = status with { Budget = job.Budget };
            await GenerateAsync(job, update => { status = update; Send(update); }, stop.Token);
            Send(status with { Kind = "done" });
            return 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            string code = e switch {
                OperationCanceledException => stop.IsCancellationRequested ? "cancelled" : "timeout",
                UnavailableModelResource => "local-model",
                PackGenerationException error => error.Code,
                HttpRequestException => "http",
                JsonException => "template",
                InvalidDataException when e.Data["SpeechFragment"] is string => "fragment",
                InvalidDataException => "pack",
                UnauthorizedAccessException or IOException => "storage",
                _ => "worker"
            };
            int? http = e is HttpRequestException { StatusCode: { } httpStatus } ? (int)httpStatus : null;
            Send(status with { Kind = "error", Code = code, HttpStatus = http, Fragment = e.Data["SpeechFragment"] as string });
            return 2;
        }
    }

    private static async Task GenerateAsync(GenerationJob job, Action<GenerationReply> progress, CancellationToken token)
    {
        if (job.Budget < 1) throw new PackGenerationException("budget");
        if (job.Candidates is null || job.Candidates.Any(c => c is null || c.PlayedCount < 1 ||
            !double.IsFinite(c.PreparationMilliseconds) || c.PreparationMilliseconds < 0 || string.IsNullOrWhiteSpace(c.Text)))
            throw new PackGenerationException("request");
        var jobs = new SpeechJobs(1, "fixed", job.Candidates.Select(c => new SpeechJob(c.Text, SpeechPack.FileName(c.Text))).ToArray());
        SpeechPackCommands.Validate(jobs);
        SpeechPackCommands.ValidateManifest(jobs, job.Model, job.Voice);
        using var audio = new BudgetSpeechSource(job);
        var output = new DirectoryInfo(job.OutputDirectory);
        output.Parent!.Create();
        string sibling = Path.Combine(output.Parent.FullName, "." + output.Name + ".popular-");
        using var exclusive = new FileStream(sibling + "writer.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        var stage = Directory.CreateDirectory(sibling + Guid.NewGuid().ToString("N"));
        try
        {
            var previous = ReadManifest(job.SourcePack);
            var old = ReadManifest(output.FullName);
            if (output.Exists && output.EnumerateFileSystemInfos().Any())
            {
                if (old?.ApiProfile is null) throw new PackGenerationException("occupied");
                var owned = old.Entries.Select(e => e.File).Append("manifest.json").Append("CityNames")
                    .Append(JourneySpeechPack.DirectoryName).Append(NavigationSpeechPack.DirectoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                CopyDirectory(output, stage, token, owned);
            }
            var entries = CopySource(job.SourcePack, previous, stage, audio, token);
            await BuildRecordings(job, audio.Profile, audio.ReadCached, audio.SynthesizeAsync, audio.SupportsCuts,
                stage, entries, progress, token);
            var result = new PackManifest(1, job.Model, job.Voice, entries.Values.ToArray()) { ApiProfile = audio.Profile };
            await using (var file = File.Create(Path.Combine(stage.FullName, "manifest.json")))
                await JsonSerializer.SerializeAsync(file, result, new JsonSerializerOptions { WriteIndented = true }, token);
            token.ThrowIfCancellationRequested();
            if (!output.Exists) Directory.Move(stage.FullName, output.FullName);
            else
            {
                string backup = sibling + "previous-" + Guid.NewGuid().ToString("N");
                Directory.Move(output.FullName, backup);
                try { Directory.Move(stage.FullName, output.FullName); }
                catch { Directory.Move(backup, output.FullName); throw; }
                CleanUp(backup);
            }
        }
        finally { CleanUp(stage.FullName); }
    }

    private static Dictionary<string, PackEntry> CopySource(string directory, PackManifest? pack, DirectoryInfo stage,
        BudgetSpeechSource audio, CancellationToken token)
    {
        var entries = new Dictionary<string, PackEntry>(StringComparer.Ordinal);
        if (!Directory.Exists(directory)) return entries;
        var source = new DirectoryInfo(directory);
        string relative = Path.GetRelativePath(source.FullName, stage.FullName);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new PackGenerationException("source");
        var owned = (pack?.Entries ?? []).Select(e => e.File).Append("manifest.json").ToHashSet(StringComparer.OrdinalIgnoreCase);
        CopyDirectory(source, stage, token, owned);
        foreach (var entry in pack?.Entries ?? [])
        {
            token.ThrowIfCancellationRequested();
            string sourceFile = Path.Combine(source.FullName, entry.File);
            if (!File.Exists(sourceFile) || File.GetAttributes(sourceFile).HasFlag(FileAttributes.ReparsePoint)) throw new PackGenerationException("source");
            SpeechPackFormat.ValidateEntry(source.FullName, entry);
            string target = Path.Combine(stage.FullName, entry.File);
            File.Copy(sourceFile, target, true);
            string origin = entry.ExactOnly ? "" : entry.VoiceProfile ?? pack!.ApiProfile ?? "";
            entries.Add(entry.Text, entry with { VoiceProfile = origin == audio.Profile ? null : origin });
        }
        return entries;
    }

    internal static async Task BuildRecordings(GenerationJob job, string profile, Func<string, byte[]?>? readCached,
        Func<string, bool, Action, CancellationToken, Task<V1SpeechGeneration.Carrier>> synthesize,
        bool supportsCuts, DirectoryInfo stage, Dictionary<string, PackEntry> entries,
        Action<GenerationReply> progress, CancellationToken token)
    {
        var ordered = job.Candidates.OrderByDescending(c => c.PlayedCount).ThenByDescending(c => c.PreparationMilliseconds)
            .ThenBy(c => c.Text, StringComparer.Ordinal).ToArray();
        var retained = ordered.Where(c => entries.ContainsKey(c.Text)).Select(c => entries[c.Text]).ToArray();
        int retainedComposed = retained.Count(entry => entry.Composed);
        int retainedWhole = retained.Length - retainedComposed;
        IEnumerable<V1SpeechJob> Jobs()
        {
            foreach (var candidate in ordered)
            {
                if (entries.ContainsKey(candidate.Text)) continue;
                var parts = SpeechFragmentPlan.Resolve(new(candidate.Text, candidate.Content));
                var fills = parts.Where(part => !part.Fixed).Select(part => part.Text).ToArray();
                foreach (var part in parts)
                    yield return new(part.Key, part.Text,
                        new(part.Text, candidate.Text, fills, part.Start, part.Start + part.Text.Length));
                yield return new(candidate.Text, candidate.Text, null);
            }
        }

        var generator = new V1SpeechGeneration(0, job.Budget, Path.Combine(job.CacheDirectory, profile),
            job.Model, job.Voice, supportsCuts, [], readCached);
        generator.PlanOrdered(Jobs(), token);
        int total = retained.Length + generator.Report().Selection.Count;
        if (total == 0) throw new PackGenerationException("budget");
        string generated = Path.Combine(stage.FullName, ".generated-" + Guid.NewGuid().ToString("N"));
        int completed = retained.Length, whole = retainedWhole, composed = retainedComposed;
        long used = 0;
        void Report(long units, int exact, int clips)
        {
            used = units;
            whole = retainedWhole + exact;
            composed = retainedComposed + clips;
            completed = whole + composed;
            progress(new("progress", Completed: completed, Total: total, Budget: job.Budget, IssuedUnits: used,
                WholeCount: whole, ComposedCount: composed));
        }

        Report(0, 0, 0);
        await generator.GenerateAsync(generated, synthesize, token, Report);
        if (completed == 0) throw new PackGenerationException("budget");
        try
        {
            if (ReadManifest(generated) is {} generatedRoot)
                foreach (var entry in generatedRoot.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    File.Copy(Path.Combine(generated, entry.File), Path.Combine(stage.FullName, entry.File), overwrite: true);
                    entries[entry.Text] = entry;
                }
            string producedFragments = Path.Combine(generated, NavigationSpeechPack.DirectoryName);
            if (ReadManifest(producedFragments) is {} produced)
            {
                string destination = stage.CreateSubdirectory(NavigationSpeechPack.DirectoryName).FullName;
                var previous = ReadManifest(destination);
                var compatible = previous is not null && previous.Model == produced.Model && previous.Voice == produced.Voice
                    && previous.ApiProfile == profile;
                var clips = (compatible ? previous!.Entries : []).ToDictionary(entry => entry.Text, StringComparer.Ordinal);
                foreach (var entry in produced.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    File.Copy(Path.Combine(producedFragments, entry.File), Path.Combine(destination, entry.File), overwrite: true);
                    clips[entry.Text] = entry;
                }
                await using var manifest = File.Create(Path.Combine(destination, "manifest.json"));
                await JsonSerializer.SerializeAsync(manifest, produced with { ApiProfile = profile, Entries = clips.Values.ToArray() },
                    cancellationToken: token);
                string provenance = Path.Combine(stage.FullName, "context-provenance.json");
                var records = new List<JsonElement>();
                if (compatible && File.Exists(provenance))
                {
                    using var prior = JsonDocument.Parse(File.ReadAllText(provenance));
                    if (prior.RootElement.ValueKind == JsonValueKind.Array)
                        records.AddRange(prior.RootElement.EnumerateArray().Where(record =>
                            !record.TryGetProperty("Key", out var key) || !produced.Entries.Any(e => e.Text == key.GetString()))
                            .Select(record => record.Clone()));
                }
                using var current = JsonDocument.Parse(File.ReadAllText(Path.Combine(generated, "context-provenance.json")));
                records.AddRange(current.RootElement.EnumerateArray().Select(record => record.Clone()));
                await File.WriteAllTextAsync(provenance, JsonSerializer.Serialize(records), token);
            }
        }
        finally { CleanUp(generated); }
        total = completed;
        Report(used, whole - retainedWhole, composed - retainedComposed);
    }

    private static PackManifest? ReadManifest(string directory)
    {
        string path = Path.Combine(directory, "manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            var pack = SpeechPackFormat.ReadManifest(path);
            foreach (var entry in pack.Entries)
            {
                SpeechPackFormat.EntryPath(directory, entry);
                if (entry.Sha256 is not { Length: 64 } || !entry.Sha256.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("Invalid speech pack checksum.");
            }
            return pack;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        { throw new PackGenerationException("source"); }
    }

    private static void CopyDirectory(DirectoryInfo source, DirectoryInfo destination, CancellationToken token, HashSet<string>? omit = null)
    {
        if (source.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new PackGenerationException("link");
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (omit?.Contains(entry.Name) == true) continue;
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new PackGenerationException("link");
            if (entry is DirectoryInfo subdirectory) CopyDirectory(subdirectory, destination.CreateSubdirectory(entry.Name), token);
            else File.Copy(entry.FullName, Path.Combine(destination.FullName, entry.Name), true);
        }
    }

    private static void CleanUp(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Console.Error.WriteLine("Temporary generation directory could not be removed."); }
    }
}
