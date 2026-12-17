using System.Text;
using System.Text.Json;
using LinkEts2Nav.Diagnostics;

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
        using var stop = new ManualResetEventSlim();
        void RequestStop(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stop.Set();
        }

        Console.CancelKeyPress += RequestStop;
        try
        {
            var recorder = DiagnosticRecorder.Start(directory);
            string? summary;
            bool written;
            try
            {
                var started = JsonSerializer.SerializeToElement(new { status = "started" });
                written = recorder.RecordDiagnostic("Main", started);
                if (written && !check)
                {
                    Console.WriteLine("诊断与录制已启动，导航功能尚未接入。按 Ctrl+C 退出。");
                    stop.Wait();
                }
            }
            finally
            {
                summary = recorder.Stop();
            }

            if (!written || summary is not null)
            {
                Console.Error.WriteLine(summary ?? "启动诊断写入失败。");
                return 1;
            }

            if (check) Console.WriteLine("启动及诊断写入自检通过。");
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= RequestStop;
        }
    }
}
