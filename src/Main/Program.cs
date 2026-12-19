using System.Text;
using System.Text.Json;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;

namespace LinkEts2Nav;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (Console.IsOutputRedirected) Console.OutputEncoding = Encoding.UTF8;
        if (args is ["--help"])
        {
            Console.WriteLine("LinkEts2Nav [--check]  使用 --check 在临时目录自检后退出。");
            return 0;
        }

        if (args.Length != 0 && args is not ["--check"])
        {
            Console.Error.WriteLine("无法识别启动参数，请使用 --help 查看用法。");
            return 2;
        }

        try
        {
            if (args is ["--check"])
            {
                var temp = Directory.CreateTempSubdirectory("LinkEts2Nav-");
                try { return Run(temp.FullName, check: true); }
                finally { temp.Delete(recursive: true); }
            }

            using var instance = new Mutex(false, "LinkEts2Nav.Standalone", out var first);
            if (!first)
            {
                Console.Error.WriteLine("导航程序已经在运行。");
                return 1;
            }

            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Run(Path.Combine(root, "LinkEts2Nav", "Diagnostics"), check: false);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"导航程序发生错误，已停止运行。{Environment.NewLine}{error}");
            return 1;
        }
    }

    private static int Run(string directory, bool check)
    {
        using var exit = new CancellationTokenSource();
        void RequestStop(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            exit.Cancel();
        }

        Console.CancelKeyPress += RequestStop;
        try
        {
            var result = 0;
            NavigationSession.Run(exit.Token, session =>
            {
                var recorder = DiagnosticRecorder.Start(directory);
                session.OnStop(() =>
                {
                    if (recorder.Stop() is not { } summary) return;
                    Console.Error.WriteLine(summary);
                    result = 1;
                });

                var started = JsonSerializer.SerializeToElement(new { status = "started" });
                if (!recorder.RecordDiagnostic("Main", started))
                {
                    result = 1;
                    exit.Cancel();
                    return;
                }

                // The self-test must leave the game's pipe free for a running instance.
                if (check)
                {
                    session.StartMainLoop(exit.Cancel);
                    return;
                }

                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("游戏输入仅支持 Windows。");

                var input = GameInputSession.Start(session.Stopping, session.ReportException, session.OnStop);
                session.StartGameLoop(input);
                Console.WriteLine("诊断与录制、游戏输入已启动，导航功能尚未接入。按 Ctrl+C 退出。");
            });

            if (check && result == 0) Console.WriteLine("启动及诊断写入自检通过。");
            return result;
        }
        finally
        {
            Console.CancelKeyPress -= RequestStop;
        }
    }
}
