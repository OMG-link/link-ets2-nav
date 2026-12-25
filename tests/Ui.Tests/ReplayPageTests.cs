using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Infrastructure;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Ui;

namespace Ui.Tests;

[SupportedOSPlatform("windows")]
public sealed class ReplayPageTests
{
    [Fact]
    public async Task ListenerAndExportsFollowTheSessionLifetime()
    {
        var token = TestContext.Current.CancellationToken;
        var scratch = Directory.CreateTempSubdirectory("link-ets2-nav-ui-");
        try
        {
            await VerifySessions(scratch.FullName, token);
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task VerifySessions(string root, CancellationToken token)
    {
        var custom = Directory.CreateDirectory(Path.Combine(root, "回放 测试")).FullName;
        var opened = new List<Uri>();
        var candidate = OperatingSystem.IsWindows()
            ? VerifyListenFailure(Path.Combine(root, "denied"), IPAddress.Any, 0, exclusive: true, token)
            : 0;
        var port = VerifyListenFailure(Path.Combine(root, "occupied"), IPAddress.Loopback, candidate, exclusive: false, token);

        using var first = new UiSession(Path.Combine(root, "first"));
        using var second = new UiSession(Path.Combine(root, "second"));
        var exporter = new ExportProbe(first.Recorder);
        first.Start(exporter, true, port, opened.Add);

        var address = Assert.Single(opened);
        Assert.Equal($"http://127.0.0.1:{port}/", address.AbsoluteUri);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, address.Port),
            Assert.Single(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(),
                endpoint => endpoint.Port == address.Port));

        Assert.Contains("保存最近回放", await client.GetStringAsync("/", token));
        Assert.Contains("pollGame", await client.GetStringAsync("/replay.js", token));
        Assert.NotEmpty(await client.GetByteArrayAsync("/replay-page.png", token));
        Assert.Equal("true", await client.GetStringAsync("/game-connected", token));
        Assert.Equal(0, exporter.Saves);

        using (var response = await Save(client, new { directory = custom }, token))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("没有可保存", (await response.Content.ReadFromJsonAsync<string>(token))!);
        }
        first.Recorder.SaveKeyframe([("Driver", new byte[] { 1 })]);
        second.Recorder.SaveKeyframe([("Driver", new byte[] { 2 })]);

        var expectedDefault = Path.Combine(AppContext.BaseDirectory, "Cache", "LinkEts2Nav", "Replays");
        Assert.Equal(expectedDefault, await client.GetFromJsonAsync<string>("/default-directory", token));
        var defaultExport = await Export(client, new { comment = "" }, token);
        try
        {
            Assert.Equal(expectedDefault, Path.GetDirectoryName(defaultExport));
            Assert.Equal("replay.log", Path.GetFileName(Assert.Single(Directory.GetFiles(defaultExport))));
        }
        finally { RemoveDefaultExport(expectedDefault, defaultExport); }

        var remark = "  第一行\n" + new string('字', 3993) + " ";
        Assert.Equal(4000, remark.Length);
        var firstExport = await Export(client, new { directory = custom, comment = remark }, token);
        Assert.Equal(custom, Path.GetDirectoryName(firstExport));
        Assert.Equal(remark, await File.ReadAllTextAsync(Path.Combine(firstExport, "comment.txt"), token));

        using var allowExport = new ManualResetEventSlim();
        var exportAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        exporter.BeforeSave = () =>
        {
            exportAdmitted.TrySetResult();
            if (!allowExport.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The test did not release the export.");
        };
        var pending = Export(client, new { directory = custom }, token);
        Task? stopping = null;
        try
        {
            await exportAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            stopping = Task.Run(first.Stop, token);
            await WaitForListenerToClose(address.Port, token);
            Assert.False(stopping.IsCompleted);
        }
        finally { allowExport.Set(); }

        var finalOldExport = await pending;
        await stopping!.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.NotEqual(firstExport, finalOldExport);
        Assert.Equal(File.ReadAllBytes(Path.Combine(firstExport, "replay.log")),
            File.ReadAllBytes(Path.Combine(finalOldExport, "replay.log")));

        second.Start(second.Recorder, false, address.Port, opened.Add);
        Assert.Single(opened);
        Assert.Equal("false", await client.GetStringAsync("/game-connected", token));
        var newExport = await Export(client, new { directory = custom }, token);
        Assert.NotEqual(finalOldExport, newExport);
        Assert.Contains(ReplayReader.Read(Path.Combine(newExport, "replay.log")), item => item.Entries["Driver"].Span.SequenceEqual(new byte[] { 2 }));
        Assert.Contains(ReplayReader.Read(Path.Combine(finalOldExport, "replay.log")), item => item.Entries["Driver"].Span.SequenceEqual(new byte[] { 1 }));
        Assert.Equal(4, exporter.Saves);
        Assert.Empty(first.Failures);
        Assert.Empty(second.Failures);
    }

    private static async Task WaitForListenerToClose(int port, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            try { await socket.ConnectAsync(IPAddress.Loopback, port, deadline.Token); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { return; }
            await Task.Delay(25, deadline.Token);
        }
    }

    private static int VerifyListenFailure(string directory, IPAddress address, int requestedPort, bool exclusive,
        CancellationToken token)
    {
        // Windows rejects the second bind without a listener. Listening on IPAddress.Any
        // would prompt for firewall access each time the test runs from a new path.
        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = exclusive
        };
        reservation.Bind(new IPEndPoint(address, requestedPort));
        var port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
        Assert.DoesNotContain(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(),
            endpoint => endpoint.Port == port);

        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var socketError = Assert.Throws<SocketException>(() => probe.Bind(new IPEndPoint(IPAddress.Loopback, port)));
        Assert.Equal(exclusive ? SocketError.AccessDenied : SocketError.AddressAlreadyInUse, socketError.SocketErrorCode);

        VerifyWarning(directory);
        VerifyWarning(null);
        return port;

        void VerifyWarning(string? logDirectory)
        {
            var original = Console.Error;
            using var output = new StringWriter();
            Console.SetError(output);
            var diagnostics = DiagnosticLog.Start(logDirectory, Guid.NewGuid(), () => 0, DiagnosticLevel.Information);
            try
            {
                var exporter = new ExportProbe();
                var context = new UiContext(token, error => Assert.Fail(error.ToString()),
                    _ => Assert.Fail("The port cannot start"), diagnostics);
                PluginUi.Start(context, exporter, new TestAvailability(), port,
                    _ => Assert.Fail("Listening must succeed before opening the browser"));
                Assert.Equal(0, exporter.Saves);
            }
            finally
            {
                diagnostics.Stop();
                Console.SetError(original);
            }

            var warning = Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
            if (logDirectory is not null)
                Assert.Equal(warning, Assert.Single(File.ReadLines(Assert.Single(Directory.GetFiles(logDirectory, "*.log")))));
            Assert.Contains("[WRN]", warning);
            Assert.Contains("[Ui]", warning);
            Assert.Contains($"http://127.0.0.1:{port}/", warning);
            Assert.Contains("将继续运行", warning);
            Assert.Contains(socketError.Message, warning);
        }
    }

    private static async Task<string> Export(HttpClient client, object payload, CancellationToken token)
    {
        using var response = await Save(client, payload, token);
        var message = await response.Content.ReadFromJsonAsync<string>(token);
        Assert.True(response.IsSuccessStatusCode, message);
        return Assert.IsType<string>(message);
    }

    private static async Task<HttpResponseMessage> Save(HttpClient client, object payload, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/save") { Content = JsonContent.Create(payload) };
        request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        return await client.SendAsync(request, token);
    }

    private static void RemoveDefaultExport(string parent, string export)
    {
        Assert.Equal(parent, Path.GetDirectoryName(Path.GetFullPath(export)));
        Directory.Delete(export, recursive: true);
    }

    private sealed class UiContext(CancellationToken stopping, Action<Exception> report,
        Action<Action> onStop, IModuleLoggerRegistry diagnostics) : IModuleContext
    {
        public CancellationToken GetStoppingToken() => stopping;
        public void ReportException(Exception error) => report(error);
        public void OnStop(Action cleanup) => onStop(cleanup);
        public IModuleLoggerRegistry GetDiagnostics() => diagnostics;
    }

    private sealed class UiSession : IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        private readonly DiagnosticLog diagnostics;
        private Action? stop;
        private bool stopped;

        internal ReplayRecorder Recorder { get; }
        internal System.Collections.Concurrent.ConcurrentQueue<Exception> Failures { get; } = new();

        internal UiSession(string directory)
        {
            var session = Guid.NewGuid();
            diagnostics = DiagnosticLog.Start(Path.Combine(directory, "diagnostics"), session, () => 0, DiagnosticLevel.Information);
            Recorder = ReplayRecorder.StartRolling(Path.Combine(directory, "recording"), 100_000_000, session, () => 1, diagnostics);
        }

        internal void Start(IReplayExporter exporter, bool available, int port, Action<Uri> openBrowser)
        {
            var context = new UiContext(stopping.Token, Failures.Enqueue, cleanup => stop = cleanup, diagnostics);
            PluginUi.Start(context, exporter, new TestAvailability { Available = available }, port, openBrowser);
            Assert.NotNull(stop);
        }

        internal void Stop()
        {
            if (stopped) return;
            stopped = true;
            stopping.Cancel();
            try { stop?.Invoke(); }
            finally
            {
                Recorder.Stop();
                diagnostics.Stop();
                stopping.Dispose();
            }
        }

        public void Dispose() => Stop();
    }
}
