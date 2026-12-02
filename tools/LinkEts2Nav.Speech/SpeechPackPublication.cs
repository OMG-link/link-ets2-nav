using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

// Both entry points supply ordered jobs (or a sampler) to this transaction.
internal static class SpeechPackPublication
{
    internal static GenerationReply Preview(GenerationJob job, string profile, CancellationToken token)
    {
        var target = PackGenerationTarget.Read(PackGenerationTarget.Resolve(job, profile), token);
        return new("preview", Directory: target.DirectoryPath, HasPack: target.HasPack, HasUnknown: target.HasUnknown);
    }

    internal static async Task<V1SpeechReport?> RunAsync(GenerationJob job, string profile, bool supportsCuts,
        Func<string, bool, Action, CancellationToken, Task<V1SpeechGeneration.Carrier>> synthesize,
        Func<V1SpeechGeneration, bool> plan, int seed, IEnumerable<V1SpeechJob>? fixedJobs,
        Action<GenerationReply>? progress, CancellationToken token)
    {
        string output = PackGenerationTarget.Resolve(job, profile);
        string parent = Path.GetDirectoryName(output)!;
        string prefix = Path.Combine(parent, "." + Path.GetFileName(output) + ".speech-");
        // Recheck confirmation against the target contents under the writer lock.
        void Confirm(PackGenerationTarget candidate)
        {
            if (job.ExistingMode is not (null or "reuse" or "replace")) throw new PackGenerationException("mode");
            if (candidate.HasPack && job.ExistingMode is null) throw new PackGenerationException("confirm");
            if (candidate.HasUnknown && job.ExistingMode == "reuse" && !job.AllowUnknown)
                throw new PackGenerationException("unknown");
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(parent);
        using var exclusive = new FileStream(prefix + "writer.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        var target = PackGenerationTarget.Read(output, token);
        Confirm(target);
        string temporary = prefix + Guid.NewGuid().ToString("N");
        string stage = Path.Combine(temporary, "pack"), generated = Path.Combine(temporary, "generated");
        try
        {
            Directory.CreateDirectory(stage);
            target.Prepare(stage, job.ExistingMode == "reuse", token);
            var generator = new V1SpeechGeneration(seed, job.Budget, temporary, job.Model, job.Voice, supportsCuts,
                fixedJobs ?? (job.TemplateMode ? TemplateSpeechJobs.Catalog() : V1SpeechGeneration.DefaultFixedJobs()),
                target: target, profile: profile, templateMode: job.TemplateMode);
            if (!plan(generator)) return null;
            var planned = generator.Report();
            if (job.TemplateMode && !supportsCuts && planned.Selection.Any(item => item.RecordingPlan is not null && item.Units > 0))
                throw new PackGenerationException("timestamps");
            int count = 0;
            void Report(long units, int whole, int fragments)
            {
                count = whole + fragments;
                progress?.Invoke(new("progress", Completed: count, Total: planned.Selection.Count,
                    Budget: job.Budget, IssuedUnits: units, WholeCount: whole, ComposedCount: fragments, PlannedUnits: planned.PlannedUnits));
            }
            Report(0, 0, 0);
            await generator.GenerateAsync(generated, synthesize, token, Report);
            if (count == 0) throw new PackGenerationException("budget");
            target.Complete(generated, job.Model, job.Voice, profile, token);
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(output)) Directory.Move(stage, output);
            else
            {
                string backup = prefix + "previous-" + Guid.NewGuid().ToString("N");
                Directory.Move(output, backup);
                try { Directory.Move(stage, output); }
                catch { Directory.Move(backup, output); throw; }
                CleanUp(backup);
            }
            return generator.Report();
        }
        finally { CleanUp(temporary); }
    }

    private static void CleanUp(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("Temporary generation directory could not be removed."); }
    }
}
