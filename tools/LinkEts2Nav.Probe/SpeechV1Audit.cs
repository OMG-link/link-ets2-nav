extern alias SpeechTool;

using System.Globalization;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Speech;
using LinkEts2Nav.Runtime;
using GenerationJob = SpeechTool::LinkEts2Nav.SpeechProtocol.GenerationJob;

namespace LinkEts2Nav.Probe;

internal static class SpeechV1Audit
{
    private sealed class CommandFailure(string diagnostic, string playerMessage) : Exception(diagnostic)
    {
        internal string PlayerMessage { get; } = playerMessage;
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static int Run(NearbyCameraScanner scanner, System.Numerics.Vector3 center, float radius, int seed,
        string output, IReadOnlyDictionary<string, string> options, bool templateMode = false)
    {
        string Display(string option) => templateMode
            ? option.Replace("--speech-v1-", "--speech-v2-", StringComparison.Ordinal) : option;
        long budget = long.Parse(options["--speech-v1-budget"], CultureInfo.InvariantCulture);
        V1SpeechGeneration? generation = null;
        using var cancellation = new CancellationTokenSource();
        string? failure = null;
        void Cancel(object? sender, ConsoleCancelEventArgs args) { args.Cancel = true; cancellation.Cancel(); }
        bool Confirm(string option, string prompt)
        {
            if (options.TryGetValue(option, out var value))
                return value switch { "yes" => true, "no" => false, _ => throw new CommandFailure($"{option} requires yes or no.", $"{Display(option)} 须为 yes 或 no。") };
            if (Console.IsInputRedirected) throw new CommandFailure($"Non-interactive execution requires {option} yes.", $"{prompt} 非交互运行请明确指定 {Display(option)} yes。");
            Console.WriteLine(prompt + " [y/N]");
            return string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase);
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            int result = 0;
            bool Sample(V1SpeechGeneration planner)
            {
                generation = planner;
                var missing = new HashSet<string>(StringComparer.Ordinal);
                result = RandomRouteAudit.Run(scanner, center, radius, 100, seed, output, cues =>
                {
                    if (templateMode)
                    {
                        foreach (var cue in cues)
                        {
                            if (cue.Content?.Template is not { } template || template.Resolve().OfType<MoreSpeechValues.CustomInstruction>().Any())
                            {
                                missing.Add(cue.Text);
                                continue;
                            }
                            var use = new SpeechTool::LinkEts2Nav.SpeechProtocol.SpeechTemplateUse(template.TemplateId, template.Arguments);
                            planner.AddTemplateCue(cue.Text, use);
                        }
                        return planner.CompleteTemplateRoute(cancellation.Token);
                    }
                    foreach (var cue in cues)
                    {
                        var parts = SpeechFragmentPlan.Resolve(cue);
                        planner.AddCue(cue.Text, parts.Select(part => new V1SpeechJob(part.Key, part.Text,
                            new(part.Text, cue.Text, parts.Where(other => !other.Fixed).Select(other => other.Text).ToArray(),
                                part.Start, part.Start + part.Text.Length))));
                    }
                    try { return planner.CompleteRoute(cancellation.Token); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        failure = error.Message;
                        Console.Error.WriteLine(failure);
                        throw;
                    }
                }, cancellation.Token);
                if (missing.Count != 0)
                {
                    failure = "Unregistered simulated announcements: " + string.Join(" / ", missing.Order(StringComparer.Ordinal));
                    Console.Error.WriteLine(failure);
                    result = 2;
                    return false;
                }
                return result == 0;
            }

            var token = cancellation.Token;
            if (options.TryGetValue("--speech-v1-pack", out var pack))
            {
                string host = Path.GetFullPath(options.GetValueOrDefault("--speech-v1-host") ?? Environment.CurrentDirectory);
                var config = options.TryGetValue("--speech-v1-config", out var file)
                    ? JsonSerializer.Deserialize<SpeechPackGenerationRequest>(File.ReadAllText(file),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidDataException("Empty speech configuration.")
                    : new(Source: "qwen");
                config = config with { Budget = budget };
                if (config.Source != "qwen" && config.ValidationError() is {} invalid) throw new CommandFailure("Invalid speech pack generation settings.", invalid);
                var local = config.Source == "local" ? SpeechOptions.LoadForGeneration(host) : null;
                var job = new GenerationJob(config.Endpoint, config.Model, config.Voice, config.ApiKey,
                    string.IsNullOrWhiteSpace(config.RequestTemplate) ? SpeechPackGeneration.DefaultRequestTemplate : config.RequestTemplate,
                    config.AuthHeader, config.AuthPrefix, [], pack == "default" ? "" : pack, host, budget, TemplateMode: templateMode);
                job = job.ConfigureSource(config.Source, local?.ModelDirectory, local?.Voice, local?.Threads ?? 2);

                using var source = new BudgetSpeechSource(job, () =>
                    QwenPackGenerator.ReadKeyAsync(options.GetValueOrDefault("--speech-v1-keys") ?? ".api-keys"));
                var preview = SpeechPackPublication.Preview(job, source.Profile, token);
                Console.WriteLine("保存目录 " + preview.Directory);
                string target = preview.Directory!;
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string routeReport = Path.GetFullPath(output);
                if (routeReport.Equals(target, comparison) || routeReport.StartsWith(target + Path.DirectorySeparatorChar, comparison))
                    throw new CommandFailure("The route report must be outside the speech pack directory.", "请将路线报告保存在语音包目录之外。");
                if (!Confirm("--speech-v1-confirm", "确认保存到此目录？")) return 1;
                string? mode = options.GetValueOrDefault("--speech-v1-existing");
                if (preview.HasPack && mode is null)
                {
                    if (Console.IsInputRedirected) throw new CommandFailure("Non-interactive execution requires an existing-pack mode.", $"请用 {Display("--speech-v1-existing")} reuse|replace 确认复用方式。");
                    Console.WriteLine("1 复用已有音频    2 重新生成并替换    其他输入取消");
                    mode = Console.ReadLine() switch { "1" => "reuse", "2" => "replace", _ => null };
                    if (mode is null) return 1;
                }
                bool allowUnknown = options.GetValueOrDefault("--speech-v1-overwrite-unknown") == "yes";
                if (preview.HasUnknown && mode == "reuse")
                {
                    allowUnknown = Confirm("--speech-v1-overwrite-unknown", PackGenerationTarget.UnknownPrompt);
                    if (!allowUnknown) return 1;
                }
                job = job with { OutputDirectory = target, ExistingMode = mode, AllowUnknown = allowUnknown };
                SpeechPackPublication.RunAsync(job, source.Profile, source.SupportsCuts, source.SynthesizeAsync, Sample, seed,
                    fixedJobs: null, progress: null, token).GetAwaiter().GetResult();
            }
            else
            {
                Sample(new V1SpeechGeneration(seed, budget, "", GenerationJob.QwenModel,
                    GenerationJob.QwenVoice, true,
                    templateMode ? TemplateSpeechJobs.Catalog() : V1SpeechGeneration.DefaultFixedJobs(),
                    target: PackGenerationTarget.Empty(), templateMode: templateMode));
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            failure = "Speech generation canceled.";
            Console.Error.WriteLine("Speech V1 generation canceled.");
            return 130;
        }
        catch (CommandFailure error)
        {
            failure = error.Message;
            Console.Error.WriteLine(error.PlayerMessage);
            return 2;
        }
        catch (PackGenerationException error)
        {
            failure = $"Speech pack generation failed: {error.Code}.";
            string playerMessage = error.Code switch
            {
                "timestamps" => "待裁切的模板需要带有可验证时间戳的合成来源，请选择 Qwen。",
                "budget" => "当前字／单词预算不足以生成下一项。",
                "confirm" or "mode" => "请选择复用已有音频或重新生成并替换。",
                "unknown" => PackGenerationTarget.UnknownPrompt,
                "link" or "occupied" => "保存目录无法使用，请检查路径及文件冲突。",
                _ => "语音包生成失败（" + error.Code + "）。"
            };
            Console.Error.WriteLine(playerMessage);
            return 2;
        }
        catch (Exception error)
        {
            failure = error.Message;
            throw;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            string report = Path.ChangeExtension(Path.GetFullPath(output), (templateMode ? ".speech-v2.json" : ".speech-v1.json"));
            if (generation is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(report)!);
                File.WriteAllText(report, JsonSerializer.Serialize(generation.Report() with { Failure = failure }, Json));
            }
        }
    }
}
