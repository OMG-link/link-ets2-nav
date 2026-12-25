using System.Runtime.Versioning;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Infrastructure;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Ui;

namespace LinkEts2Nav;

public static class NavigationDriver
{
    public static int Run(string dataDirectory, string pipeName, int port, Action<Uri> openBrowser,
        CancellationToken exit) => ReportNavigationFailure(() =>
    {
        RunSession(Path.Combine(dataDirectory, "Diagnostics"), exit, (session, diagnostics) =>
        {
            var recorder = session.StartRecorder(Path.Combine(dataDirectory, "Replay"), diagnostics);
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("游戏输入仅支持 Windows。");
            StartLive(session, recorder, diagnostics, pipeName, port, openBrowser);
        });
        return 0;
    });

    public static int Replay(string dataDirectory, string path, long? startFrame, CancellationToken exit) =>
        ReportNavigationFailure(() =>
        {
            RunSession(Path.Combine(dataDirectory, "Diagnostics"), exit, (session, diagnostics) =>
            {
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("游戏输入仅支持 Windows。");
                StartPlayback(session, diagnostics, path, startFrame);
                session.RequestCompletion();
            });
            return 0;
        });

    public static int Rerecord(string dataDirectory, string source, string output, CancellationToken exit)
    {
        var rerecord = new RerecordSession(source, output);
        try
        {
            RunSession(Path.Combine(dataDirectory, "Diagnostics"), exit, (session, diagnostics) =>
            {
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("游戏输入仅支持 Windows。");
                rerecord.Start(session, diagnostics, session.RequestCompletion);
            });
            if (rerecord.CompletedFrame is long frame)
            {
                Console.WriteLine($"重录结束，已处理至第 {frame} 帧。输出文件：{rerecord.OutputPath}");
                return 0;
            }
            Console.Error.WriteLine("重录已取消。");
        }
        catch (Exception error)
        {
            ReportFailure("重录失败", error);
        }

        if (rerecord.CreatedOutput)
            Console.Error.WriteLine($"已保留输出文件，文件可能不完整：{rerecord.OutputPath}");
        return 1;
    }

    public static int SelfTest(string dataDirectory, CancellationToken exit) => ReportNavigationFailure(() =>
    {
        var logPath = Path.Combine(dataDirectory, "Diagnostics");
        SessionRecording? recording = null;
        RunSession(logPath, exit, (session, diagnostics) =>
        {
            // Leave the game's pipe free for a running instance.
            var recorder = session.StartRecorder(Path.Combine(dataDirectory, "Replay"), diagnostics);
            recording = session.ConfigureRecording(recorder);
            session.StartMainLoop(session.RequestCompletion);
        });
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
        return 0;
    });

    private static void RunSession(string logPath, CancellationToken exit, Action<NavigationSession, DiagnosticLog> initialize)
    {
        NavigationSession.Run(exit, session =>
        {
            var diagnostics = DiagnosticLog.Start(logPath, session.Id, session.CurrentFrame, DiagnosticLevel.Information);
            session.OnStop(diagnostics.Stop);
            var log = diagnostics.Register(NavigationSession.ModuleName);
            log.Write(DiagnosticLevel.Information, "导航会话已启动。");
            initialize(session, diagnostics);
        });
    }

    private static int ReportNavigationFailure(Func<int> run)
    {
        try { return run(); }
        catch (Exception error)
        {
            ReportFailure("导航程序发生错误，已停止运行", error);
            return 1;
        }
    }

    private static void ReportFailure(string message, Exception error)
    {
        var location = error.Data[NavigationSession.ErrorFrameKey] is long frame ? $"（第 {frame} 帧）" : "";
        Console.Error.WriteLine($"{message}{location}。{Environment.NewLine}{error}");
    }

    [SupportedOSPlatform("windows")]
    private static void StartLive(NavigationSession session, ReplayRecorder recorder, DiagnosticLog diagnostics,
        string pipeName, int port, Action<Uri> openBrowser)
    {
        var context = session.Modules.CreateContext(diagnostics);
        var input = GameInputSession.Start(context, recorder, pipeName);
        var gdm = GameDataManager.Start(context, recorder, input);
        PluginUi.Start(context, recorder, input, port, openBrowser);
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

    [SupportedOSPlatform("windows")]
    private static void StartPlayback(NavigationSession session, DiagnosticLog diagnostics, string path, long? startFrame)
    {
        var recorder = ReplayRecorder.StartBlackHole();
        session.OnStop(recorder.Stop);
        ReplayPlayback.Run(path, startFrame,
            lifetime => StartReplayModules(lifetime.CreateContext(diagnostics), recorder),
            session.SetReplayFrame, session.IsStopping);
    }

    [SupportedOSPlatform("windows")]
    internal static ReplayFrameSession StartReplayModules(IModuleContext context, ReplayRecorder recorder)
    {
        var input = GameInputSession.StartReplay(context, recorder);
        var gdm = GameDataManager.StartReplay(context, recorder, input);
        return new(input, ReplayModules(input, gdm), gdm.SynchronizeFrame);
    }

    [SupportedOSPlatform("windows")]
    internal static ReplayModule[] ReplayModules(GameInputSession input, GameDataManager gdm) =>
        [new(GameInputSession.ModuleName, input, input), new(GameDataManager.ModuleName, gdm, gdm)];
}
