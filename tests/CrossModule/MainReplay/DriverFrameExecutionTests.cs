using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using LinkEts2Nav;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Tests;
using static Main.Tests.RerecordInputTests;

namespace Main.Tests;

[Collection(nameof(ConsoleOutputCollection))]
[SupportedOSPlatform("windows")]
public sealed class DriverFrameExecutionTests
{
    private const string GameLogLine = "[ufs] dlc pool: 1 packs";

    [Fact]
    public async Task BothFormalDriversExecuteAndCompleteAFrameThroughTheSameMethods()
    {
        // Earlier tests can warm up the JIT until RunGameFrame is inlined and disappears
        // from both stacks. Observe the first live and rerecorded frames in a fresh process.
        var directory = Directory.CreateTempSubdirectory("driver-frames-");
        try
        {
            var result = await StartupTests.Run(directory, TestHost.FrameProbe);
            Assert.True(result.Exit == 0, result.Output + result.Error);
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static async Task ObserveBothDrivers(DirectoryInfo directory)
    {
        var live = directory.CreateSubdirectory("live");
        await File.WriteAllTextAsync(Path.Combine(live.FullName, "game.log.txt"), GameLogLine + Environment.NewLine,
            TestContext.Current.CancellationToken);
        var snapshot = GameSample.Full(userDirectory: live.FullName);
        var liveStack = await ObserveLiveFrame(live, snapshot, port: 0);
        AssertCompletedFrame(Assert.Single(live.GetFiles("*.lnr", SearchOption.AllDirectories)).FullName);

        var offline = directory.CreateSubdirectory("offline");
        var source = Path.Combine(offline.FullName, "source.log");
        var output = Path.Combine(offline.FullName, "output.log");
        var inputs = GameReplayData.EncodeFrame(
            [new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, snapshot)],
            [new(GameLogInputKind.History, GameLogLine)]);
        Write(source, [Keyframe(0), (1, RecordKind.Input, Entries((GameInputSession.ModuleName, inputs))), End(1)]);
        var rerecordStack = await ObserveFrame(exit => NavigationDriver.Rerecord(offline.FullName, source, output, exit));
        AssertCompletedFrame(output);

        var dispatch = typeof(NavigationSession).GetMethod("RunGameFrame", BindingFlags.NonPublic | BindingFlags.Static);
        var execute = typeof(NavigationSession).GetMethod("ExecuteFrame", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(dispatch);
        Assert.NotNull(execute);
        AssertFrameMethods("Live", liveStack, dispatch, execute);
        AssertFrameMethods("Rerecord", rerecordStack, dispatch, execute);
    }

    [Fact]
    public async Task OccupiedManagementPortDoesNotInterruptLiveFramesOrRecording()
    {
        var directory = Directory.CreateTempSubdirectory("driver-occupied-");
        try
        {
            using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            occupied.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)occupied.LocalEndPoint!).Port;
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "game.log.txt"),
                GameLogLine + Environment.NewLine, TestContext.Current.CancellationToken);
            await ObserveLiveFrame(directory, GameSample.Full(userDirectory: directory.FullName), port);
            AssertCompletedFrame(Assert.Single(directory.GetFiles("*.lnr", SearchOption.AllDirectories)).FullName);
            var warnings = directory.GetFiles("*.log", SearchOption.AllDirectories)
                .SelectMany(file => File.ReadLines(file.FullName)).Where(line => line.Contains("[Ui]"));
            Assert.Contains($"127.0.0.1:{port}/", Assert.Single(warnings));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<MethodBase[]> ObserveLiveFrame(DirectoryInfo directory, byte[] snapshot, int port)
    {
        var opened = new List<Uri>();
        var host = TestHost.Isolated(directory.FullName) with { Port = port, OpenBrowser = opened.Add };
        using var pipe = new NamedPipeServerStream(host.PipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Message, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 128 * 1024);
        var stack = await ObserveFrame(
            exit => NavigationDriver.Run(host.DataDirectory, host.PipeName, host.Port, host.OpenBrowser, exit),
            async stopping =>
            {
                await pipe.WaitForConnectionAsync(stopping);
                await pipe.WriteAsync(snapshot, stopping);
            });
        if (port == 0)
        {
            var page = Assert.Single(opened);
            Assert.Equal("127.0.0.1", page.Host);
            Assert.True(page.Port > 0);
        }
        else Assert.Empty(opened);
        return stack;
    }

    private static async Task<MethodBase[]> ObserveFrame(Func<CancellationToken, int> run,
        Func<CancellationToken, Task>? send = null)
    {
        var original = Console.Error;
        using var observer = new WarningObserver(original);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var exit = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Console.SetError(observer);
        var command = Task.Run(() => run(exit.Token), TestContext.Current.CancellationToken);
        try
        {
            if (send is not null) await send(timeout.Token);
            await Task.WhenAny(command, observer.ObservedFrame.Task).WaitAsync(timeout.Token);
            Assert.True(observer.ObservedFrame.Task.IsCompleted, "The command ended before the observed frame executed.");
            return await observer.ObservedFrame.Task;
        }
        finally
        {
            if (send is not null || !observer.ObservedFrame.Task.IsCompleted) exit.Cancel();
            try { Assert.Equal(0, await command.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None)); }
            finally { Console.SetError(original); }
        }
    }

    private static void AssertFrameMethods(string driver, MethodBase[] stack, MethodInfo dispatch, MethodInfo execute)
    {
        var dispatchIndex = Array.IndexOf(stack, dispatch);
        Assert.True(dispatchIndex >= 0, $"{driver} did not enter {dispatch.DeclaringType}.{dispatch.Name}. Stack: {Describe(stack)}");
        Assert.True(Array.IndexOf(stack, execute) > dispatchIndex,
            $"{driver} did not enter {execute.DeclaringType}.{execute.Name}. Stack: {Describe(stack)}");
    }

    private static string Describe(IEnumerable<MethodBase> stack) =>
        string.Join(" <- ", stack.Where(method => method.Module == typeof(NavigationSession).Module)
            .Select(method => $"{method.DeclaringType}.{method.Name}"));

    private static void AssertCompletedFrame(string path)
    {
        var rows = ReplayReader.Read(path).ToArray();
        var input = Assert.Single(rows, row => row.Kind == RecordKind.Input &&
            row.Entries.TryGetValue(GameInputSession.ModuleName, out var data) &&
            GameReplayData.DecodeFrame(data).Log.Any(line => line.Line == GameLogLine));
        var end = Assert.Single(rows, row => row.Kind == RecordKind.FrameEnd && row.Frame == input.Frame);
        Assert.True(Array.IndexOf(rows, input) < Array.IndexOf(rows, end));
    }

    private sealed class WarningObserver(TextWriter output) : TextWriter
    {
        public override Encoding Encoding => output.Encoding;

        public override void WriteLine(string? value) => output.WriteLine(value);
        internal TaskCompletionSource<MethodBase[]> ObservedFrame { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Write(string? value)
        {
            if (value is not null && value.Contains("[GameInput]", StringComparison.Ordinal) &&
                value.Contains("数量不符", StringComparison.Ordinal))
                ObservedFrame.TrySetResult(new StackTrace().GetFrames().Select(frame => frame.GetMethod())
                    .OfType<MethodBase>().ToArray());
            output.Write(value);
        }
    }
}
