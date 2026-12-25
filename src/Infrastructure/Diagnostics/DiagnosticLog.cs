using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace LinkEts2Nav.Diagnostics;

public enum DiagnosticLevel { Debug, Information, Warning, Error }

public interface IModuleLoggerRegistry
{
    IModuleLogger Register(string module);
}

public interface IModuleLogger
{
    void Write(DiagnosticLevel level, string messageTemplate, params object?[] values);
}

public sealed class DiagnosticLog : IModuleLoggerRegistry
{
    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}");
    private static readonly MessageTemplateTextFormatter EventFormatter = new(
        "{Timestamp:O} [{Level:u3}] [{NavSession}] [{NavFrame}] [{NavModule:l}] {NavRenderedMessage:l}{NewLine}{Exception}");

    private readonly object gate = new();
    private readonly Guid sessionId;
    private readonly Func<long> currentFrame;
    private readonly FileFailures failures = new();
    private readonly Logger logger;
    private bool stopped;

    public static DiagnosticLog Start(string? directory, Guid sessionId, Func<long> currentFrame,
        DiagnosticLevel consoleMinimumLevel) => new(directory, sessionId, currentFrame, consoleMinimumLevel);

    private DiagnosticLog(string? directory, Guid sessionId, Func<long> currentFrame,
        DiagnosticLevel consoleMinimumLevel)
    {
        this.sessionId = sessionId;
        this.currentFrame = currentFrame;
        var configuration = new LoggerConfiguration().MinimumLevel.Debug()
            .WriteTo.Sink(new ConsoleOutput(), restrictedToMinimumLevel: ToLogEventLevel(consoleMinimumLevel));
        if (directory is not null)
        {
            try
            {
                Directory.CreateDirectory(directory);
                configuration.WriteTo.Fallible(sinks => sinks.File(EventFormatter,
                    Path.Combine(directory, "diagnostics-.log"), rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: 10_000_000, rollOnFileSizeLimit: true, retainedFileCountLimit: 7), failures);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            {
                failures.Report(error.Message);
            }
        }

        logger = configuration.CreateLogger();
    }

    public IModuleLogger Register(string module)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            ArgumentException.ThrowIfNullOrWhiteSpace(module);
            return new ModuleLogger(this, module);
        }
    }

    internal ILogger ForModule(string name) =>
        logger.ForContext(new ModuleContext(sessionId, name));

    internal void Write(ILogger source, DiagnosticLevel level, string messageTemplate, object?[] values)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref stopped), this);
        var frame = currentFrame();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            source.ForContext(new FrameContext(frame)).Write(ToLogEventLevel(level), messageTemplate, values);
        }
    }

    private static LogEventLevel ToLogEventLevel(DiagnosticLevel level) => level switch
    {
        DiagnosticLevel.Debug => LogEventLevel.Debug,
        DiagnosticLevel.Information => LogEventLevel.Information,
        DiagnosticLevel.Warning => LogEventLevel.Warning,
        DiagnosticLevel.Error => LogEventLevel.Error,
        _ => throw new ArgumentOutOfRangeException(nameof(level))
    };

    public void Stop()
    {
        lock (gate)
        {
            if (stopped) return;
            Volatile.Write(ref stopped, true);
            try { logger.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures.Report(error.Message);
            }
        }
    }

    // A message can describe another module or frame. Keep the header independent of those properties.
    private sealed class ModuleContext(Guid sessionId, string name) : ILogEventEnricher
    {
        private readonly LogEventProperty session = new("NavSession", new ScalarValue(sessionId));
        private readonly LogEventProperty module = new("NavModule", new ScalarValue(name));

        public void Enrich(LogEvent entry, ILogEventPropertyFactory properties)
        {
            entry.AddOrUpdateProperty(session);
            entry.AddOrUpdateProperty(module);
        }
    }

    private sealed class FrameContext(long frame) : ILogEventEnricher
    {
        public void Enrich(LogEvent entry, ILogEventPropertyFactory properties)
        {
            // Render once for both sinks, before this and ModuleContext set the header fields.
            using var message = new StringWriter();
            MessageFormatter.Format(entry, message);
            entry.AddOrUpdateProperty(properties.CreateProperty("NavRenderedMessage", message.ToString()));
            entry.AddOrUpdateProperty(properties.CreateProperty("NavFrame", frame));
        }
    }

    private sealed class ConsoleOutput : ILogEventSink
    {
        public void Emit(LogEvent entry)
        {
            var output = entry.Level >= LogEventLevel.Warning ? Console.Error : Console.Out;
            using var line = new StringWriter(output.FormatProvider) { NewLine = output.NewLine };
            EventFormatter.Format(entry, line);
            try { output.Write(line.ToString()); }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // The console can be closed independently of the file sink.
            }
        }
    }

    // Keep Serilog's failure reporting local to this session, including failures during file rotation.
    private sealed class FileFailures : ILoggingFailureListener
    {
        private int reported;

        public void OnLoggingFailed(object sender, LoggingFailureKind kind, string message,
            IReadOnlyCollection<LogEvent>? events, Exception? exception) =>
            Report(exception?.Message ?? message);

        internal void Report(string detail)
        {
            if (Interlocked.Exchange(ref reported, 1) != 0) return;
            // Reporting through the logger would send the warning back to the failing file sink.
            try { Console.Error.WriteLine($"诊断日志文件操作失败，导航继续运行。本轮仅提示一次。{detail}"); }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // Standard error may already be closed.
            }
        }
    }
}

internal sealed class ModuleLogger : IModuleLogger
{
    private readonly DiagnosticLog owner;
    private readonly ILogger source;

    internal ModuleLogger(DiagnosticLog owner, string module)
    {
        this.owner = owner;
        source = owner.ForModule(module);
    }

    public void Write(DiagnosticLevel level, string messageTemplate, params object?[] values) =>
        owner.Write(source, level, messageTemplate, values);
}
