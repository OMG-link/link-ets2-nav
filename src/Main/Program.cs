using System.Diagnostics;
using System.Text;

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
        (string Source, string Output)? rerecord = null;
        if (args is ["--rerecord", var source, "--output", var output] &&
            IsPathArgument(source) && IsPathArgument(output))
        {
            if (Path.EndsInDirectorySeparator(output) || Directory.Exists(output))
            {
                Console.Error.WriteLine("重录输出需要提供文件名。请使用 --help 查看用法。");
                return 2;
            }

            try { rerecord = (Path.GetFullPath(source), Path.GetFullPath(output)); }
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
                try { return RunWithExit(exit => NavigationDriver.SelfTest(temp.FullName, exit)); }
                finally { temp.Delete(recursive: true); }
            }

            using var instance = new Mutex(false, host.InstanceName, out var first);
            if (!first)
            {
                Console.Error.WriteLine("导航程序已经在运行。");
                return 1;
            }

            return RunWithExit(exit =>
            {
                if (rerecord is { } command)
                    return NavigationDriver.Rerecord(host.DataDirectory, command.Source, command.Output, exit);
                if (replay is not null)
                    return NavigationDriver.Replay(host.DataDirectory, replay, startFrame, exit);
                return NavigationDriver.Run(host.DataDirectory, host.PipeName, host.Port, host.OpenBrowser, exit);
            });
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

    private static int RunWithExit(Func<CancellationToken, int> run)
    {
        using var exit = new CancellationTokenSource();
        void RequestStop(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            exit.Cancel();
        }

        Console.CancelKeyPress += RequestStop;
        try { return run(exit.Token); }
        finally { Console.CancelKeyPress -= RequestStop; }
    }
}
