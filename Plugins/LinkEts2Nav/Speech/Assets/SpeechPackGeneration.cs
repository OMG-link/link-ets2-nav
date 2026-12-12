using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Runtime;

public sealed record SpeechPackGenerationRequest(string Endpoint = "", string Model = "", string Voice = "", string? ApiKey = null,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long Budget = 0,
    string? RequestTemplate = null, string AuthHeader = "Authorization", string AuthPrefix = "Bearer ",
    string Source = "api", string? OutputDirectory = null, string? ExistingMode = null, bool AllowUnknown = false)
{
    public override string ToString() => nameof(SpeechPackGenerationRequest);

    internal string? ValidationError()
    {
        if (ExistingMode is not (null or "reuse" or "replace")) return "请选择语音包复用方式。";
        if (Budget <= 0) return "字／单词预算须为正整数。";
        if (Source == "local") return null;
        if (Source == "qwen") return ApiKey?.Any(char.IsControl) == true ? "请填写有效的 Qwen API 密钥。" : null;
        if (Source != "api") return "请选择合成来源。";
        if (!HttpAddress(Endpoint) || string.IsNullOrWhiteSpace(Model) || string.IsNullOrWhiteSpace(Voice))
            return "请填写有效的 HTTP 或 HTTPS API 地址、模型和音色。";
        return null;
    }

    private static bool HttpAddress(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0;
}
public enum SpeechPackGenerationPhase { Idle, Running, Succeeded, Failed, Cancelled }
public sealed record SpeechPackGenerationStatus(SpeechPackGenerationPhase Phase, int Completed, int Total, string Message,
    string? OutputDirectory, long Budget = 0, long IssuedUnits = 0, int WholeCount = 0, int ComposedCount = 0, long PlannedUnits = 0);

internal sealed class SpeechPackDirectoryReservedException() : InvalidOperationException("The speech pack directory is reserved by an active generation job.");

/// <summary>One private generation job per host. Pages can reconnect and observe its state without resubmitting a request.</summary>
public sealed class SpeechPackGeneration
{
    public const string DefaultRequestTemplate = """{"model":"{{model}}","voice":"{{voice}}","input":"{{text}}","response_format":"wav"}""";
    public static SpeechPackGeneration Current { get; } = new(AppContext.BaseDirectory, SpeechPackSettings.Current,
        () => SpeechUsageReports.Current?.Collector.Capture(), templateMode: true);
    private readonly string host;
    private readonly SpeechPackSettings settings;
    private readonly Func<SpeechUsageSnapshot?> liveUsage;
    private readonly string worker;
    private readonly bool templateMode;
    private readonly object gate = new();
    private readonly SemaphoreSlim selectionWriter = new(1, 1);
    private string? reservedDirectory;
    private CancellationTokenSource? active;
    private Task jobTask = Task.CompletedTask;
    private bool applying;
    private SpeechPackGenerationStatus status = new(SpeechPackGenerationPhase.Idle, 0, 0, "", null);
    public SpeechPackGenerationStatus Status { get { lock (gate) return status; } }

    internal SpeechPackGeneration(string host, SpeechPackSettings settings, Func<SpeechUsageSnapshot?> liveUsage, string? worker = null,
        bool templateMode = false)
    {
        this.host = Path.GetFullPath(host); this.settings = settings; this.liveUsage = liveUsage;
        this.worker = worker ?? SpeechWorker.AssemblyPath(this.host);
        this.templateMode = templateMode;
    }

    public bool TryStart(SpeechPackGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (gate)
        {
            if (active is not null) return false;
            var stop = active = new();
            applying = false;
            status = new(SpeechPackGenerationPhase.Running, 0, 0, templateMode ? "正在准备模拟路线。" : "正在读取语音播放统计。", null, request.Budget);
            jobTask = Task.Run(() => GenerateAsync(request, stop));
            return true;
        }
    }

    public bool TryCancel()
    {
        lock (gate) return CancelLocked();
    }

    internal Task CancelAndWaitAsync()
    {
        lock (gate) { CancelLocked(); return jobTask; }
    }

    private bool CancelLocked()
    {
        if (active is null || applying || active.IsCancellationRequested) return false;
        active.Cancel();
        status = status with { Message = "正在取消生成。" };
        return true;
    }

    public async Task<SpeechPackSelection> SelectPackAsync(string directory, CancellationToken token = default)
    {
        await selectionWriter.WaitAsync(token);
        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                string resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory.Trim(), host));
                lock (gate)
                    if (reservedDirectory is { } reserved && UsesDirectory(resolved, reserved))
                        throw new SpeechPackDirectoryReservedException();
            }
            return await settings.SaveAsync(directory, token);
        }
        finally { selectionWriter.Release(); }
    }

    private static bool UsesDirectory(string selected, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return selected.Equals(candidate, comparison) || selected.StartsWith(candidate + Path.DirectorySeparatorChar, comparison);
    }

    internal sealed class Failure(string diagnostic, string playerMessage) : Exception(diagnostic)
    {
        internal string PlayerMessage { get; } = playerMessage;
    }

    private async Task GenerateAsync(SpeechPackGenerationRequest request, CancellationTokenSource stop)
    {
        var token = stop.Token;
        SpeechPackGenerationPhase phase;
        string message;
        string? applied = null;
        try
        {
            if (request.ValidationError() is { } invalid) throw new Failure("Invalid speech pack generation request.", invalid);
            RequireWorker();
            var candidates = templateMode ? [] : await ReadCandidatesAsync(token);
            var job = CreateJob(request, candidates);
            var preview = await RunWorkerAsync(job with { Preview = true }, token);
            string output = preview.Directory ?? throw new Failure("The generation worker did not return an output directory.", "生成工具未返回保存目录。");
            job = job with { OutputDirectory = output };
            await selectionWriter.WaitAsync(token);
            try { lock (gate) reservedDirectory = output; }
            finally { selectionWriter.Release(); }
            lock (gate) status = status with { Message = "正在生成语音包。", OutputDirectory = output };
            await RunWorkerAsync(job, token);
            await selectionWriter.WaitAsync();
            try
            {
                lock (gate)
                {
                    applying = true;
                    status = status with { Message = "正在校验并保存语音包选择。" };
                }
                await settings.SaveAsync(Path.GetRelativePath(host, output));
            }
            finally { selectionWriter.Release(); }
            applied = output; phase = SpeechPackGenerationPhase.Succeeded;
            message = "已生成并选用语音包，重启导航插件后生效。";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            phase = stop.IsCancellationRequested ? SpeechPackGenerationPhase.Cancelled : SpeechPackGenerationPhase.Failed;
            if (phase == SpeechPackGenerationPhase.Failed) NavigationLogReporter.ReportFailure("Speech pack generation failed", e);
            message = phase == SpeechPackGenerationPhase.Cancelled ? "已取消，完成的录音可在下次生成时复用。" : e switch
            {
                Failure known => known.PlayerMessage,
                UnauthorizedAccessException or IOException => "读取或保存语音文件失败，请检查目录权限和可用空间。",
                JsonException or InvalidDataException => "语音统计、设置或语音包格式无效。",
                _ => "生成工具未能完成任务，请检查语音设置和工具安装。"
            };
        }
        lock (gate)
        {
            status = status with { Phase = phase, Message = message, OutputDirectory = applied };
            active = null; applying = false; reservedDirectory = null;
        }
        stop.Dispose();
    }

    internal async Task<object> PreviewAsync(SpeechPackGenerationRequest request, CancellationToken token)
    {
        RequireWorker();
        var reply = await RunWorkerAsync(CreateJob(request, []) with { Preview = true }, token);
        return new { reply.Directory, reply.HasPack, reply.HasUnknown };
    }

    private GenerationJob CreateJob(SpeechPackGenerationRequest request, GenerationCandidate[] candidates)
    {
        string template = string.IsNullOrWhiteSpace(request.RequestTemplate) ? DefaultRequestTemplate : request.RequestTemplate;
        var options = request.Source == "local" ? SpeechOptions.LoadForGeneration(host) : null;
        var job = new GenerationJob(request.Endpoint, request.Model, request.Voice, request.ApiKey, template,
            request.AuthHeader, request.AuthPrefix, candidates, request.OutputDirectory ?? "", host, request.Budget,
            ExistingMode: request.ExistingMode, AllowUnknown: request.AllowUnknown, TemplateMode: templateMode);
        return job.ConfigureSource(request.Source, options?.ModelDirectory, options?.Voice, options?.Threads ?? 2);
    }

    private async Task<GenerationCandidate[]> ReadCandidatesAsync(CancellationToken token)
    {
        var usage = liveUsage();
        if (usage is null)
        {
            string path = Path.Combine(host, "Cache", "LinkEts2Nav", "SpeechUsage", "summary.json");
            if (!File.Exists(path)) throw new Failure("No speech playback statistics are available.", "尚无实际播放统计。行驶并播放导航提示后可生成。");
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            usage = await JsonSerializer.DeserializeAsync<SpeechUsageSnapshot>(file, cancellationToken: token);
        }
        if (usage is not { Schema: 1, MetricVersion: 1, Entries: not null }) throw new Failure("Unsupported speech usage statistics version.", "不支持此语音统计版本。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in usage.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry is null || string.IsNullOrWhiteSpace(entry.Text) || (entry.PlayedCount > 0 && entry.Text.Length > 2048)
                || !seen.Add(entry.Text) || entry.PlayedCount < 0
                || !double.IsFinite(entry.PreparationMilliseconds) || entry.PreparationMilliseconds < 0)
                throw new Failure("Speech usage statistics contain invalid or duplicate entries.", "语音播放统计包含无效或重复的记录。");
        }
        var candidates = usage.Entries.Where(e => e.PlayedCount > 0)
            .Select(e => new GenerationCandidate(e.Text, e.PlayedCount, e.PreparationMilliseconds, e.Content)).ToArray();
        if (candidates.Length == 0) throw new Failure("Speech usage statistics contain no played cues.", "尚无实际播放的短语。行驶并播放导航提示后可生成。");
        return candidates;
    }

    private void RequireWorker()
    {
        if (!File.Exists(worker)) throw new Failure(SpeechWorker.MissingMessage(worker), SpeechWorker.MissingPlayerMessage(worker));
    }

    private async Task<GenerationReply> RunWorkerAsync(GenerationJob job, CancellationToken token)
    {
        RequireWorker();
        var start = SpeechWorker.CreateStartInfo(worker);
        start.ArgumentList.Add(GenerationJob.Mode);
        using var child = new Process { StartInfo = start };
        try { if (!child.Start()) throw new IOException("The operating system did not create a process."); }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new Failure(SpeechWorker.StartFailureMessage(worker, error.Message), SpeechWorker.StartFailurePlayerMessage(worker));
        }
        var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        Task<GenerationReply?>? progress = null;
        try
        {
            var input = child.StandardInput.BaseStream;
            try
            {
                await JsonSerializer.SerializeAsync(input, job, cancellationToken: token);
                await input.WriteAsync("\n"u8.ToArray(), token);
                await input.FlushAsync(token);
            }
            catch (IOException error)
            {
                throw new Failure(SpeechWorker.StartFailureMessage(worker, error.Message), SpeechWorker.StartFailurePlayerMessage(worker));
            }
            using var cancelInput = token.Register(() => { try { child.StandardInput.Close(); } catch (IOException) { } });
            progress = ReadProgressAsync(child.StandardOutput, input, job, token);
            var result = await progress;
            await child.WaitForExitAsync();
            if (child.ExitCode != 0 || result is null)
                throw new Failure($"Speech generation worker exited unexpectedly ({worker}, exit code {child.ExitCode}).",
                    $"语音生成工具意外退出（{worker}，退出代码 {child.ExitCode}）。");
            return result;
        }
        finally
        {
            // EOF cooperatively cancels HTTP work and lets the worker clean its staging folder.
            try { child.StandardInput.Close(); } catch (IOException) { }
            if (!child.HasExited)
            {
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
                catch (TimeoutException) { if (!child.HasExited) child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            }
            await errors;
            // A synthesis request can already be in flight when Cancel is clicked. Drain its reported cost before publishing the final state.
            if (token.IsCancellationRequested && progress is not null)
            {
                try { await progress; }
                catch (Exception ex) when (ex is Failure or IOException or JsonException or OperationCanceledException) { }
            }
        }
    }

    private async Task<GenerationReply?> ReadProgressAsync(StreamReader output, Stream input, GenerationJob job, CancellationToken token)
    {
        await using var simulation = job.TemplateMode && !job.Preview && SpeechRouteSimulation.Current is { } start
            ? new SpeechRouteSimulation(start, token) : null;
        GenerationReply? done = null;
        long maximumItems = job.TemplateMode ? long.MaxValue : job.Candidates.Sum(candidate =>
            1L + LinkEts2Nav.Core.SpeechFragmentPlan.Resolve(new(candidate.Text, candidate.Content)).Count);
        while (await output.ReadLineAsync() is { } line)
        {
            var reply = JsonSerializer.Deserialize<GenerationReply>(line);
            if (reply?.Kind == "error")
            {
                string http = reply.HttpStatus is { } code ? $" (HTTP {code})" : "";
                throw new Failure($"Speech generation worker reported {reply.Code ?? "an unknown error"}{http}.", Describe(reply));
            }
            if (job.TemplateMode && !job.Preview && done is null && reply is { Kind: "sample", Total: > 0 } && reply.Budget == job.Budget)
            {
                if (simulation is null) throw new Failure("No game position is available for speech simulation.",
                    "请进入游戏并等待地图和车辆位置就绪，再生成语音包。");
                lock (gate) status = status with { Message = $"正在回放模拟路线，目标 {reply.Total} 条。" };
                SpeechSampleBatch sample;
                try { sample = await simulation.SampleAsync(reply.Total, token); }
                catch (System.Threading.Channels.ChannelClosedException error)
                {
                    throw new Failure(error.InnerException?.Message ?? error.Message, "模拟路线回放未能完成，请查看导航日志。");
                }
                await JsonSerializer.SerializeAsync(input, sample, cancellationToken: token);
                await input.WriteAsync("\n"u8.ToArray(), token);
                await input.FlushAsync(token);
                continue;
            }
            var prior = Status;
            if (job.Preview && reply is { Kind: "preview", Directory: not null } && done is null)
            {
                done = reply;
                continue;
            }
            if (done is not null || reply is null || reply.Kind is not ("progress" or "done") || reply.Budget != job.Budget
                || reply.PlannedUnits < reply.IssuedUnits || reply.PlannedUnits > job.Budget
                || reply.IssuedUnits < prior.IssuedUnits || reply.IssuedUnits > job.Budget || reply.WholeCount < prior.WholeCount
                || reply.ComposedCount < prior.ComposedCount || (long)reply.WholeCount + reply.ComposedCount != reply.Completed
                || reply.Completed > reply.Total || reply.Total > maximumItems || reply.Kind == "done" && (reply.Total == 0 || reply.Completed != reply.Total))
                throw new Failure("The speech generation worker reported invalid progress.", "语音生成工具返回了无效的进度。");
            if (reply.Kind == "done") done = reply;
            lock (gate) status = status with { Message = "正在生成语音包。", Completed = reply.Completed, Total = reply.Total, IssuedUnits = reply.IssuedUnits,
                WholeCount = reply.WholeCount, ComposedCount = reply.ComposedCount, PlannedUnits = reply.PlannedUnits };
        }
        return done;
    }

    private static string Describe(GenerationReply reply) => reply.Code switch
    {
        "api" => "请检查 API 地址、模型和音色。",
        "budget" => "当前字／单词预算不足以生成下一项，请提高预算后重试。",
        "local-model" => "内置 Kokoro 模型无法使用，请检查语音模型目录及其文件。",
        "template" => "请求模板须为 JSON 对象，并包含值为 {{text}} 的字符串。",
        "auth" => "请检查 API 密钥、认证请求头和前缀。",
        "wav" => "API 返回的音频须为 24 kHz、单声道、16 位 PCM WAV。",
        "timestamps" => "待裁切的模板需要带有可验证时间戳的合成来源，请选择 Qwen。",
        "sample" => "模拟路线回放结果无效。",
        "fragment" => $"无法验证片段的切点：{reply.Fragment}。",
        "http" when reply.HttpStatus is >= 100 and <= 599 => $"语音 API 返回 HTTP {reply.HttpStatus}。",
        "http" => "无法连接语音 API，或响应超过音频大小上限。",
        "timeout" => "语音 API 请求超时。",
        "confirm" or "mode" => "请选择复用已有音频或重新生成并替换。",
        "unknown" => "目标目录中存在无法识别的旧数据，是否覆盖？",
        "storage" or "link" or "occupied" => "生成目录无法使用，请检查目录权限、文件冲突和可用空间。",
        "pack" or "source" => "语音包条目、格式或大小不符合要求。",
        _ => "语音生成工具未能完成任务。"
    };
}
