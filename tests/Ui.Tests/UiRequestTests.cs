using System.Net;
using System.Text.Json;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Ui;
using Microsoft.AspNetCore.Http;

namespace Ui.Tests;

internal sealed class TestAvailability : IGameAvailability
{
    internal bool Available { get; set; }
    internal int Queries { get; private set; }

    public bool GetGameAvailability()
    {
        Queries++;
        return Available;
    }
}

internal sealed class ExportProbe(IReplayExporter? recorder = null) : IReplayExporter
{
    internal int Saves;
    internal volatile Action? BeforeSave;

    public void SaveReplay(string directory, string? comment)
    {
        Interlocked.Increment(ref Saves);
        BeforeSave?.Invoke();
        recorder?.SaveReplay(directory, comment);
    }
}

public sealed class UiRequestTests
{
    private const int Port = 49123;
    private const string Origin = "http://127.0.0.1:49123";
    private readonly TestAvailability input = new();
    private readonly ExportProbe exporter = new();
    private readonly UiRequests requests;

    public UiRequestTests()
    {
        // PluginUi registers one handler per session, with a fresh context per request.
        requests = new(exporter, input, TestContext.Current.CancellationToken, error => Assert.Fail(error.ToString()));
    }

    [Fact]
    public async Task EachLocalQueryReadsTheCurrentAvailabilityOnce()
    {
        var queries = 0;
        foreach (var connected in new[] { false, false, true, false, false, true })
        {
            input.Available = connected;
            var context = Request("/game-connected");
            using var body = new MemoryStream();
            context.Response.Body = body;
            await requests.Handle(context);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Equal(connected, JsonSerializer.Deserialize<bool>(body.ToArray()));
            Assert.Equal(++queries, input.Queries);
        }

        foreach (var host in new[] { new HostString("localhost", Port), new HostString("127.0.0.1", Port + 1) })
        {
            var wrongHost = Request("/game-connected");
            wrongHost.Request.Host = host;
            await requests.Handle(wrongHost);
            Assert.Equal(StatusCodes.Status403Forbidden, wrongHost.Response.StatusCode);
        }
        Assert.Equal(queries, input.Queries);
        Assert.Equal(0, exporter.Saves);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://localhost:49123")]
    [InlineData("http://127.0.0.1:49124")]
    [InlineData("http://example.test")]
    public async Task ForeignOrMissingOriginsCannotExport(string? origin) =>
        await RejectSave(new { directory = AppContext.BaseDirectory }, StatusCodes.Status403Forbidden, origin);

    [Fact]
    public async Task InvalidDirectoriesAndLongCommentsDoNotReachTheExporter()
    {
        var missing = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        foreach (var directory in new[] { null, "", "relative", missing })
            await RejectSave(new { directory }, StatusCodes.Status400BadRequest);
        await RejectSave(new { directory = AppContext.BaseDirectory, comment = new string('字', 4001) },
            StatusCodes.Status400BadRequest);
    }

    private async Task RejectSave(object payload, int status, string? origin = Origin)
    {
        var context = Request("/save");
        context.Request.Method = HttpMethods.Post;
        if (origin is not null) context.Request.Headers.Origin = origin;
        context.Request.ContentType = "application/json";
        using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(payload));
        context.Request.Body = body;
        await requests.Handle(context);
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0, exporter.Saves);
    }

    private static DefaultHttpContext Request(string path)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalPort = Port;
        context.Request.Host = new HostString("127.0.0.1", Port);
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        return context;
    }
}
