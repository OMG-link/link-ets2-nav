using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LinkEts2Nav.Ui;

public static class PluginUi
{
    private static int browserOpened;

    [SupportedOSPlatform("windows")]
    public static void Start(CancellationToken stopping, Action<Exception> reportException, Action<Action> onStop,
        IReplayExporter recorder, IModuleLoggerRegistry diagnostics, IGameAvailability input, int port,
        Action<Uri> openBrowser)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(openBrowser);
        var log = diagnostics.Register("Ui");
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = Timeout.InfiniteTimeSpan);
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 256 * 1024;
            options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
        });

        var app = builder.Build();
        try
        {
            app.Run(new UiRequests(recorder, input, stopping, reportException).Handle);
            app.StartAsync(stopping).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException error) when (
            stopping.IsCancellationRequested && error.CancellationToken == stopping)
        {
            Dispose(app);
            return;
        }
        catch (Exception error) when (IsListenFailure(error))
        {
            Dispose(app);
            log.Write(DiagnosticLevel.Warning, "无法监听管理页 {Address}，导航程序将继续运行。原因：{Reason}",
                $"http://{IPAddress.Loopback}:{port}/", error.GetBaseException().Message);
            return;
        }
        catch
        {
            Dispose(app);
            throw;
        }

        onStop(() =>
        {
            try { app.StopAsync().GetAwaiter().GetResult(); }
            finally { Dispose(app); }
        });

        if (Interlocked.Exchange(ref browserOpened, 1) == 0)
        {
            var address = new Uri(app.Urls.Single());
            try { openBrowser(address); }
            catch (Win32Exception error)
            {
                log.Write(DiagnosticLevel.Warning, "无法打开管理页 {Address}。原因：{Reason}",
                    address.AbsoluteUri, error.Message);
            }
        }
    }

    private static bool IsListenFailure(Exception error) =>
        error is IOException or SocketException or UnauthorizedAccessException ||
        error is AggregateException aggregate && aggregate.InnerExceptions.All(IsListenFailure);

    private static void Dispose(WebApplication app) =>
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
