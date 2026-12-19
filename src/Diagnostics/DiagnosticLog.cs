using LinkEts2Nav.Shared;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace LinkEts2Nav.Diagnostics;

public enum DiagnosticLevel { Debug, Information, Warning, Error }

public sealed class DiagnosticLog
{
    private readonly object gate = new();
    private readonly Guid sessionId;
    private readonly Func<long> currentFrame;
    private readonly FileFailures failures = new();
    private readonly Logger? logger;
    private bool stopped;

    public static DiagnosticLog Start(string directory, Guid sessionId, Func<long> currentFrame) =>
        new(directory, sessionId, currentFrame);

    internal DiagnosticLog(string directory, Guid sessionId, Func<long> currentFrame, long fileSize = 10_000_000)
    {
        this.sessionId = sessionId;
        this.currentFrame = currentFrame;
        try
        {
            Directory.CreateDirectory(directory);
            logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Fallible(sinks => sinks.File(
                    Path.Combine(directory, "diagnostics-.log"),
                    outputTemplate: "{Timestamp:O} [{Level:u3}] [{NavSession}] [{NavFrame}] [{NavModule:l}] {Message:lj}{NewLine}{Exception}",
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: fileSize, rollOnFileSizeLimit: true, retainedFileCountLimit: 7),
                    failures)
                .CreateLogger();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            failures.Warning.Report(error.Message);
        }
    }

    public ModuleLogger Register(string module)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            return new ModuleLogger(this, module);
        }
    }

    internal ILogger? ForModule(string name) =>
        logger?.ForContext(new ModuleContext(sessionId, name));

    internal void Write(ILogger? source, DiagnosticLevel level, string messageTemplate, object?[] values)
    {
        var frame = currentFrame();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            source?.ForContext(new FrameContext(frame)).Write(level switch
            {
                DiagnosticLevel.Debug => LogEventLevel.Debug,
                DiagnosticLevel.Information => LogEventLevel.Information,
                DiagnosticLevel.Warning => LogEventLevel.Warning,
                DiagnosticLevel.Error => LogEventLevel.Error,
                _ => throw new ArgumentOutOfRangeException(nameof(level))
            }, messageTemplate, values);
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            try { logger?.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures.Warning.Report(error.Message);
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
        public void Enrich(LogEvent entry, ILogEventPropertyFactory properties) =>
            entry.AddOrUpdateProperty(properties.CreateProperty("NavFrame", frame));
    }

    // Keep Serilog's failure reporting local to this session, including failures during file rotation.
    private sealed class FileFailures : ILoggingFailureListener
    {
        internal readonly StorageWarning Warning = new("诊断日志");
        public void OnLoggingFailed(object sender, LoggingFailureKind kind, string message,
            IReadOnlyCollection<LogEvent>? events, Exception? exception) =>
            Warning.Report(exception?.Message ?? message);
    }
}

public sealed class ModuleLogger
{
    private readonly DiagnosticLog owner;
    private readonly ILogger? source;

    internal ModuleLogger(DiagnosticLog owner, string module)
    {
        this.owner = owner;
        source = owner.ForModule(module);
    }

    public void Write(DiagnosticLevel level, string messageTemplate, params object?[] values) =>
        owner.Write(source, level, messageTemplate, values);
}
