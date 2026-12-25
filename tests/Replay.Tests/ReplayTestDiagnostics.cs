using LinkEts2Nav.Diagnostics;

namespace Replay.Tests;

internal sealed class ReplayTestDiagnostics : IModuleLoggerRegistry, IModuleLogger
{
    internal List<string> Registrations { get; } = [];
    internal List<(string Template, object?[] Values)> Warnings { get; } = [];

    public IModuleLogger Register(string module)
    {
        Registrations.Add(module);
        return this;
    }

    public void Write(DiagnosticLevel level, string messageTemplate, params object?[] values)
    {
        if (level != DiagnosticLevel.Warning)
            throw new InvalidOperationException($"Unexpected replay log level: {level}");
        Warnings.Add((messageTemplate, values));
    }
}
