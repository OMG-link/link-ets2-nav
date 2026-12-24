using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Infrastructure;

namespace LinkEts2Nav;

// A replay can replace all business modules while keeping its log and recorder.
internal sealed class ModuleLifetime(Action<Exception> reportException) : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly Stack<Action> cleanup = new();
    private bool disposed;

    internal CancellationToken Stopping => stopping.Token;
    internal void OnStop(Action stop) => cleanup.Push(stop);

    internal IModuleContext CreateContext(IModuleLoggerRegistry diagnostics, Action<Exception>? report = null) =>
        new Context(this, diagnostics, report ?? reportException);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            Stop(stopping.Cancel);
            while (cleanup.TryPop(out var stop)) Stop(stop);
        }
        finally { stopping.Dispose(); }
    }

    private void Stop(Action stop)
    {
        try { stop(); }
        catch (Exception error) { reportException(error); }
    }

    private sealed class Context(ModuleLifetime lifetime, IModuleLoggerRegistry diagnostics,
        Action<Exception> report) : IModuleContext
    {
        private readonly CancellationToken stopping = lifetime.Stopping;
        public CancellationToken GetStoppingToken() => stopping;
        public void ReportException(Exception error) => report(error);
        public void OnStop(Action cleanup) => lifetime.OnStop(cleanup);
        public IModuleLoggerRegistry GetDiagnostics() => diagnostics;
    }
}
