using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Ui;

namespace Ui.Tests;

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
        var opens = 0;
        VerifyListenFailure(Path.Combine(root, "occupied"), IPAddress.Loopback, exclusive: false, token);
        if (OperatingSystem.IsWindows())
            VerifyListenFailure(Path.Combine(root, "denied"), IPAddress.Any, exclusive: true, token);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(UiRequests.Origin)
        };
        var available = false;
        var queries = 0;
        var saves = 0;
        using var allowExport = new ManualResetEventSlim();
        var exportAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockNextExport = false;
        using var first = new UiSession(Path.Combine(root, "first"));
        using var second = new UiSession(Path.Combine(root, "second"));
        first.Start(() =>
        {
            Interlocked.Increment(ref queries);
            return Volatile.Read(ref available);
        }, (target, comment) =>
        {
            Interlocked.Increment(ref saves);
            if (Volatile.Read(ref blockNextExport))
            {
                exportAdmitted.TrySetResult();
                if (!allowExport.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The test did not release the export.");
            }
            first.Recorder.SaveReplay(target, comment);
        }, () => opens++);

        Assert.Equal(1, opens);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, UiRequests.Port),
            Assert.Single(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(),
                endpoint => endpoint.Port == UiRequests.Port));

        Assert.Contains("保存最近回放", await client.GetStringAsync("/", token));
        Assert.Contains("pollGame", await client.GetStringAsync("/replay.js", token));
        Assert.NotEmpty(await client.GetByteArrayAsync("/replay-page.png", token));
        foreach (var connected in new[] { false, false, true, false, false, true })
        {
            Volatile.Write(ref available, connected);
            Assert.Equal(connected ? "true" : "false", await client.GetStringAsync("/game-connected", token));
        }
        Assert.Equal(6, queries);
        Assert.Equal(0, saves);

        using (var wrongHost = new HttpRequestMessage(HttpMethod.Get, "/game-connected"))
        {
            wrongHost.Headers.Host = "localhost:28571";
            using var response = await client.SendAsync(wrongHost, token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        Assert.Equal(6, queries);

        foreach (var origin in new[] { null, "http://localhost:28571", "http://example.test" })
        {
            using var response = await Save(client, new { directory = custom }, token, origin);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        foreach (var badPath in new[] { "", "relative", Path.Combine(custom, "missing") })
        {
            using var response = await Save(client, new { directory = badPath }, token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using (var response = await Save(client, new { directory = (string?)null }, token))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await Save(client, new { directory = custom, comment = new string('字', 4001) }, token))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, saves);
        Assert.Empty(Directory.GetFileSystemEntries(custom));

        using (var response = await Save(client, new { directory = custom }, token))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("没有可保存", (await response.Content.ReadFromJsonAsync<string>(token))!);
        }
        first.Recorder.SaveKeyframe([("Main", new byte[] { 1 })]);
        second.Recorder.SaveKeyframe([("Main", new byte[] { 2 })]);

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

        Volatile.Write(ref blockNextExport, true);
        var pending = Export(client, new { directory = custom }, token);
        Task? stopping = null;
        try
        {
            await exportAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            stopping = Task.Run(first.Stop, token);
            await WaitForListenerToClose(token);
            Assert.False(stopping.IsCompleted);
        }
        finally { allowExport.Set(); }

        var finalOldExport = await pending;
        await stopping!.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.NotEqual(firstExport, finalOldExport);
        Assert.Equal(File.ReadAllBytes(Path.Combine(firstExport, "replay.log")),
            File.ReadAllBytes(Path.Combine(finalOldExport, "replay.log")));

        second.Start(() => false, second.Recorder.SaveReplay, () => opens++);
        Assert.Equal(1, opens);
        Assert.Equal("false", await client.GetStringAsync("/game-connected", token));
        var newExport = await Export(client, new { directory = custom }, token);
        Assert.NotEqual(finalOldExport, newExport);
        Assert.Contains(ReplayReader.Read(Path.Combine(newExport, "replay.log")), item => item.Entries["Main"].Span.SequenceEqual(new byte[] { 2 }));
        Assert.Contains(ReplayReader.Read(Path.Combine(finalOldExport, "replay.log")), item => item.Entries["Main"].Span.SequenceEqual(new byte[] { 1 }));
        Assert.Equal(4, saves);
        Assert.Empty(first.Failures);
        Assert.Empty(second.Failures);
    }

    private static async Task WaitForListenerToClose(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            try { await socket.ConnectAsync(IPAddress.Loopback, UiRequests.Port, deadline.Token); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { return; }
            await Task.Delay(25, deadline.Token);
        }
    }

    private static void VerifyListenFailure(string directory, IPAddress address, bool exclusive,
        CancellationToken token)
    {
        // Windows rejects the second bind without a listener. Listening on IPAddress.Any
        // would prompt for firewall access each time the test runs from a new path.
        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = exclusive
        };
        reservation.Bind(new IPEndPoint(address, UiRequests.Port));
        Assert.DoesNotContain(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(),
            endpoint => endpoint.Port == UiRequests.Port);

        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var socketError = Assert.Throws<SocketException>(() => probe.Bind(new IPEndPoint(IPAddress.Loopback, UiRequests.Port)));
        Assert.Equal(exclusive ? SocketError.AccessDenied : SocketError.AddressAlreadyInUse, socketError.SocketErrorCode);

        VerifyWarning(directory);
        VerifyWarning(null);

        void VerifyWarning(string? logDirectory)
        {
            var original = Console.Error;
            using var output = new StringWriter();
            Console.SetError(output);
            var diagnostics = DiagnosticLog.Start(logDirectory, Guid.NewGuid(), () => 0, DiagnosticLevel.Information);
            try
            {
                PluginUi.Start(token, error => Assert.Fail(error.ToString()), _ => Assert.Fail("The port cannot start"),
                    (_, _) => Assert.Fail("No save was submitted"), diagnostics.Register("Ui"), () => false,
                    () => Assert.Fail("Listening must succeed before opening the browser"));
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
            Assert.Contains(UiRequests.Origin, warning);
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

    private static async Task<HttpResponseMessage> Save(HttpClient client, object payload, CancellationToken token,
        string? origin = UiRequests.Origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/save") { Content = JsonContent.Create(payload) };
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await client.SendAsync(request, token);
    }

    private static void RemoveDefaultExport(string parent, string export)
    {
        Assert.Equal(parent, Path.GetDirectoryName(Path.GetFullPath(export)));
        Directory.Delete(export, recursive: true);
    }

    private sealed class UiSession(string directory) : IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        private readonly DiagnosticLog diagnostics = DiagnosticLog.Start(
            Path.Combine(directory, "diagnostics"), Guid.NewGuid(), () => 0, DiagnosticLevel.Information);
        private Action? stop;
        private bool stopped;

        internal ReplayRecorder Recorder { get; } = ReplayRecorder.Start(
            Path.Combine(directory, "recording"), Guid.NewGuid(), () => 1);
        internal System.Collections.Concurrent.ConcurrentQueue<Exception> Failures { get; } = new();

        internal void Start(Func<bool> available, Action<string, string?> save, Action openBrowser)
        {
            PluginUi.Start(stopping.Token, Failures.Enqueue, cleanup => stop = cleanup,
                save, diagnostics.Register("Ui"), available, openBrowser);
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
