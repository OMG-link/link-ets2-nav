using LinkEts2Nav.Diagnostics;

namespace LinkEts2Nav.Infrastructure;

public interface IModuleContext
{
    CancellationToken GetStoppingToken();
    void ReportException(Exception error);
    void OnStop(Action cleanup);
    IModuleLoggerRegistry GetDiagnostics();
}
