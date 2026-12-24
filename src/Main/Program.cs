using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Ui;

namespace LinkEts2Nav;

internal sealed record DriverHost(string DataDirectory, string InstanceName, string PipeName, int Port, Action<Uri> OpenBrowser)
{
    internal static DriverHost Standalone => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkEts2Nav"),
        "LinkEts2Nav.Standalone", "LinkEts2Nav.Game", 28571, Open);

    private static void Open(Uri address)
    {
        using var browser = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
    }
}

internal static class Program
{
    private static int Main(string[] args) => RunCommand(args, DriverHost.Standalone);

    internal static int RunCommand(string[] args, DriverHost host)
    {
        if (Console.IsOutputRedirected) Console.OutputEncoding = Encoding.UTF8;
        if (args is ["--help"])
        {
            Console.WriteLine("LinkEts2Nav [--check | --replay <文件> [--from-frame <帧号>]]");
            Console.WriteLine("LinkEts2Nav --rerecord <原回放文件> --output <输出文件>");
            Console.WriteLine("使用 --check 在临时目录自检。使用 --replay 回放导出的 replay.log。");
            return 0;
        }

        string? replay = null;
        long? startFrame = null;
        RerecordSession? rerecord = null;
        if (args is ["--rerecord", var source, "--output", var output] &&
            IsPathArgument(source) && IsPathArgument(output))
        {
            if (Path.EndsInDirectorySeparator(output) || Directory.Exists(output))
            {
                Console.Error.WriteLine("重录输出需要提供文件名。请使用 --help 查看用法。");
                return 2;
            }

            try { rerecord = new(Path.GetFullPath(source), Path.GetFullPath(output)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            {
                Console.Error.WriteLine("重录路径无效。请使用 --help 查看用法。");
                return 2;
            }
        }
        else if (args is ["--replay", var path] && IsPathArgument(path))
            replay = path;
        else if (args is ["--replay", var replayPath, "--from-frame", var start] &&
            IsPathArgument(replayPath) && long.TryParse(start, out var number) && number >= 0)
        {
            replay = replayPath;
            startFrame = number;
        }
        else if (args.Length != 0 && args is not ["--check"])
        {
            Console.Error.WriteLine("无法识别启动参数，请使用 --help 查看用法。");
            return 2;
        }

        try
        {
            if (args is ["--check"])
            {
                var temp = Directory.CreateTempSubdirectory("LinkEts2Nav-");
                try { return Run(host with { DataDirectory = temp.FullName }, check: true); }
                finally { temp.Delete(recursive: true); }
            }

            using var instance = new Mutex(false, host.InstanceName, out var first);
            if (!first)
            {
                Console.Error.WriteLine("导航程序已经在运行。");
                return 1;
            }

            return Run(host, check: false, replay, startFrame, rerecord);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"导航程序发生错误，已停止运行。{Environment.NewLine}{error}");
            return 1;
        }
    }

    private static bool IsPathArgument(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value is not ("--check" or "--replay" or "--from-frame" or "--rerecord" or "--output" or "--help");

    private static int Run(DriverHost host, bool check, string? replay = null, long? startFrame = null,
        RerecordSession? rerecord = null)
    {
        using var exit = new CancellationTokenSource();
        void RequestStop(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            exit.Cancel();
        }

        Console.CancelKeyPress += RequestStop;
        try { return Run(host, check, replay, startFrame, rerecord, exit); }
        finally { Console.CancelKeyPress -= RequestStop; }
    }

    internal static int Run(DriverHost host, bool check, string? replay, long? startFrame,
        RerecordSession? rerecord, CancellationTokenSource exit)
    {
        try
        {
            var logPath = Path.Combine(host.DataDirectory, "Diagnostics");
            SessionRecording? recording = null;
            NavigationSession.Run(exit.Token, session =>
            {
                var diagnostics = DiagnosticLog.Start(logPath, session.Id, session.CurrentFrame, DiagnosticLevel.Information);
                session.OnStop(diagnostics.Stop);
                var log = diagnostics.Register("Main");
                log.Write(DiagnosticLevel.Information, "导航会话已启动。");

                if (rerecord is not null)
                {
                    if (!OperatingSystem.IsWindows())
                        throw new PlatformNotSupportedException("游戏输入仅支持 Windows。");
                    rerecord.Start(session, diagnostics, exit.Cancel);
                    return;
                }

                if (replay is not null)
                {
                    if (!OperatingSystem.IsWindows())
                        throw new PlatformNotSupportedException("游戏输入仅支持 Windows。");
                    var playbackRecorder = ReplayRecorder.StartBlackHole();
                    session.OnStop(playbackRecorder.Stop);
                    ReplayPlayback.Run(replay, startFrame, CreatePlaybackFactory(playbackRecorder, diagnostics),
                        session.SetReplayFrame, session.IsStopping);
                    exit.Cancel();
                    return;
                }

                var recorder = session.StartRecorder(Path.Combine(host.DataDirectory, "Replay"));

                // The self-test must leave the game's pipe free for a running instance.
                if (check)
                {
                    recording = session.ConfigureRecording(recorder);
                    session.StartMainLoop(exit.Cancel);
                    return;
                }

                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("游戏输入仅支持 Windows。");

                StartLive(session, recorder, diagnostics, host);
            });

            if (rerecord is not null)
            {
                if (rerecord.CompletedFrame is long frame)
                {
                    Console.WriteLine($"重录结束，已处理至第 {frame} 帧。输出文件：{rerecord.OutputPath}");
                    return 0;
                }

                Console.Error.WriteLine("重录已取消。");
                ReportIncompleteOutput(rerecord);
                return 1;
            }

            if (check)
            {
                if (!Directory.Exists(logPath) || !Directory.EnumerateFiles(logPath, "*.log").Any(file => new FileInfo(file).Length > 0))
                {
                    Console.Error.WriteLine("诊断写入自检失败。");
                    return 1;
                }
                if (recording?.LastCompleteFrame != 1)
                {
                    Console.Error.WriteLine("回放写入自检失败。");
                    return 1;
                }
                Console.WriteLine("启动、诊断及回放写入自检通过。");
            }
            return 0;
        }
        catch (Exception error) when (rerecord is not null)
        {
            var location = error.Data["NavigationFrame"] is long frame &&
                error.Data["NavigationModule"] is string module ? $"第 {frame} 帧的 {module} 模块发生错误。" : "";
            Console.Error.WriteLine($"重录失败。{location}{Environment.NewLine}{error}");
            ReportIncompleteOutput(rerecord);
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void StartLive(NavigationSession session, ReplayRecorder recorder, DiagnosticLog diagnostics, DriverHost host)
    {
        var input = GameInputSession.Start(session.Stopping, session.ReportException, session.OnStop, recorder, diagnostics, host.PipeName);
        var gdm = GameDataManager.Start(session.Stopping, session.ReportException, session.OnStop, recorder, diagnostics, input);
        PluginUi.Start(session.Stopping, session.ReportException, session.OnStop, recorder, diagnostics, input, host.Port, host.OpenBrowser);
        StartRecordingGameLoop(session, recorder, input, gdm);
        Console.WriteLine("游戏输入已启动，导航功能尚未接入。按 Ctrl+C 退出。");
    }

    [SupportedOSPlatform("windows")]
    internal static void StartRecordingGameLoop(NavigationSession session, ReplayRecorder recorder,
        GameInputSession input, GameDataManager gdm, (Func<bool> Prepare, Action<bool> Finish)? source = null)
    {
        session.ConfigureRecording(recorder, ReplayModules(input, gdm)
            .Select(module => module.CaptureSource()).ToArray());
        session.StartGameLoop(input, gdm.SynchronizeFrame, source);
    }

    private static void ReportIncompleteOutput(RerecordSession rerecord)
    {
        if (rerecord.CreatedOutput)
            Console.Error.WriteLine($"已保留输出文件，文件可能不完整：{rerecord.OutputPath}");
    }

    [SupportedOSPlatform("windows")]
    private static Func<Action<Action>, ReplayFrameSession> CreatePlaybackFactory(ReplayRecorder recorder,
        DiagnosticLog diagnostics) => onStop => StartReplayModules(onStop, recorder, diagnostics);

    [SupportedOSPlatform("windows")]
    internal static ReplayFrameSession StartReplayModules(Action<Action> onStop, ReplayRecorder recorder,
        DiagnosticLog diagnostics)
    {
        var input = GameInputSession.StartReplay(onStop, recorder, diagnostics);
        var gdm = GameDataManager.StartReplay(onStop, recorder, diagnostics, input);
        return new(input, ReplayModules(input, gdm), GameDataManager.ModuleName, gdm.SynchronizeFrame);
    }

    [SupportedOSPlatform("windows")]
    internal static ReplayModule[] ReplayModules(GameInputSession input, GameDataManager gdm) =>
        [new(GameInputSession.ModuleName, input, input), new(GameDataManager.ModuleName, gdm, gdm)];
}
