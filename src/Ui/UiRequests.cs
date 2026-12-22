using System.Globalization;
using System.Net;
using System.Text.Json;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using Microsoft.AspNetCore.Http;

namespace LinkEts2Nav.Ui;

internal sealed class UiRequests(IReplayExporter recorder, IGameAvailability input,
    CancellationToken stopping, Action<Exception> reportException)
{
    internal const int Port = 28571;
    private const string Authority = "127.0.0.1:28571";
    internal const string Origin = "http://" + Authority;
    private const int CommentLimit = 4000;
    private static readonly string DefaultDirectory =
        Path.Combine(AppContext.BaseDirectory, "Cache", "LinkEts2Nav", "Replays");
    private static readonly Asset Page = new("index.html", "text/html; charset=utf-8");
    private static readonly Asset Styles = new("replay.css", "text/css; charset=utf-8");
    private static readonly Asset Script = new("replay.js", "text/javascript; charset=utf-8");
    private static readonly Asset Illustration = new("replay-page.png", "image/png");

    internal async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.Connection = "close";
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

        try
        {
            if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) || !IsLocalRequest(request))
            {
                await Respond(context, StatusCodes.Status403Forbidden, "仅允许本机管理页访问。");
                return;
            }

            if (stopping.IsCancellationRequested)
            {
                await Respond(context, StatusCodes.Status503ServiceUnavailable, "管理页正在重启，请稍后重试。");
                return;
            }

            if (HttpMethods.IsGet(request.Method))
            {
                switch (request.Path.Value)
                {
                    case "/": await Page.Send(context); return;
                    case "/replay.css": await Styles.Send(context); return;
                    case "/replay.js": await Script.Send(context); return;
                    case "/replay-page.png": await Illustration.Send(context); return;
                    case "/game-connected": await response.WriteAsJsonAsync(input.GetGameAvailability()); return;
                    case "/default-directory": await response.WriteAsJsonAsync(DefaultDirectory); return;
                }
            }

            if (request.Path.Value == "/save" && HttpMethods.IsPost(request.Method))
            {
                await Save(context);
                return;
            }

            await Respond(context, StatusCodes.Status404NotFound, "找不到请求的页面。");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client left. An admitted export has already finished independently of this connection.
        }
        catch (IOException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The connection closed while reading the request or writing the response.
        }
        catch (Exception error)
        {
            reportException(error);
            context.Abort();
        }
    }

    private static bool IsLocalRequest(HttpRequest request)
    {
        if (!string.Equals(request.Host.Value, Authority, StringComparison.Ordinal))
            return false;

        var origin = request.Headers.Origin;
        if (origin.Count != 0 || HttpMethods.IsPost(request.Method))
        {
            if (origin.Count != 1 || !string.Equals(origin[0], Origin, StringComparison.Ordinal))
                return false;
        }

        var site = request.Headers["Sec-Fetch-Site"];
        return site.Count == 0 || (site.Count == 1 &&
            (site[0] == "same-origin" || (site[0] == "none" && HttpMethods.IsGet(request.Method))));
    }

    private async Task Save(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
        {
            await Respond(context, StatusCodes.Status415UnsupportedMediaType, "请求须使用 JSON 格式。");
            return;
        }

        string? directory;
        string? comment;
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted))
        {
            reading.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: reading.Token);
                if (body.RootElement.ValueKind != JsonValueKind.Object ||
                    !ReadText(body.RootElement, "directory", allowNull: false, out directory) ||
                    !ReadText(body.RootElement, "comment", allowNull: true, out comment))
                {
                    await Respond(context, StatusCodes.Status400BadRequest, "保存请求的目录或备注格式无效。");
                    return;
                }
            }
            catch (JsonException)
            {
                await Respond(context, StatusCodes.Status400BadRequest, "保存请求的 JSON 格式无效。");
                return;
            }
            catch (BadHttpRequestException error)
            {
                await Respond(context, error.StatusCode, "无法读取保存请求，请检查备注和目录后重试。");
                return;
            }
            catch (OperationCanceledException) when (
                reading.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
            {
                await Respond(context, StatusCodes.Status503ServiceUnavailable, "暂时无法接收保存请求，请稍后重试。");
                return;
            }
        }

        if (comment?.Length > CommentLimit)
        {
            await Respond(context, StatusCodes.Status400BadRequest, "回放备注最多可输入 4,000 个字符。");
            return;
        }

        if (directory is not null && !IsExistingDirectory(directory))
        {
            await Respond(context, StatusCodes.Status400BadRequest, "保存位置无效，请重新选择完整的文件夹路径。");
            return;
        }

        context.RequestAborted.ThrowIfCancellationRequested();
        if (stopping.IsCancellationRequested)
        {
            await Respond(context, StatusCodes.Status503ServiceUnavailable, "管理页正在重启，请稍后重试。");
            return;
        }

        // Kestrel drains this request before Main stops its recorder. The export has no client cancellation token.
        var parent = directory ?? DefaultDirectory;
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        string target;
        try
        {
            target = Path.GetFullPath(Path.Combine(parent, $"{timestamp}_{Guid.NewGuid():N}"));
            if (directory is null)
                Directory.CreateDirectory(parent);

            recorder.SaveReplay(target, comment is "" ? null : comment);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            await Respond(context, StatusCodes.Status400BadRequest, "保存位置无效，请重新选择完整的文件夹路径。");
            return;
        }
        catch (ReplaySaveException error)
        {
            var message = directory is not null && error.InnerException is (IOException or UnauthorizedAccessException)
                ? $"{error.Message} 请检查保存位置是否仍可写入，或重新选择目录。"
                : error.Message;
            await Respond(context, StatusCodes.Status409Conflict, message);
            return;
        }
        catch (Exception error) when (directory is null && error is (IOException or UnauthorizedAccessException))
        {
            await Respond(context, StatusCodes.Status409Conflict, "无法创建默认保存位置，请检查目录权限或更改保存位置。");
            return;
        }

        await context.Response.WriteAsJsonAsync(target);
    }

    private static bool IsExistingDirectory(string value) =>
        !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value) && Directory.Exists(value);

    private static bool ReadText(JsonElement body, string name, bool allowNull, out string? text)
    {
        text = null;
        if (!body.TryGetProperty(name, out var value))
            return true;
        if (value.ValueKind == JsonValueKind.Null)
            return allowNull;
        if (value.ValueKind != JsonValueKind.String)
            return false;
        try { text = value.GetString(); }
        catch (InvalidOperationException) { return false; }
        return true;
    }

    private static Task Respond(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(message);
    }

    private sealed class Asset(string name, string contentType)
    {
        internal async Task Send(HttpContext context)
        {
            await using var content = typeof(UiRequests).Assembly.GetManifestResourceStream("Ui." + name)
                ?? throw new InvalidOperationException($"UI resource is missing: {name}");
            context.Response.ContentType = contentType;
            context.Response.ContentLength = content.Length;
            await content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }
}
