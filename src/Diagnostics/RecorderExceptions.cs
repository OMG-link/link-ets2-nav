namespace LinkEts2Nav.Diagnostics;

/// <summary>Saving the replay failed. Recording can continue.</summary>
public sealed class ReplaySaveException : Exception
{
    internal ReplaySaveException(string message, Exception? cause = null) : base(message, cause) { }
}

/// <summary>
/// The recorder could not record its own failure. Perform essential cleanup
/// and rethrow unchanged through every layer. Main must stop the plugin on the
/// main thread and forward this exception there from other thread boundaries.
/// Never swallow it or convert it to false, a replay save failure, or a callback error.
/// </summary>
public sealed class FatalDiagnosticException : Exception
{
    internal FatalDiagnosticException(Exception original, Exception recording)
        : base("诊断与录制无法记录自身错误，插件必须停止。", new AggregateException(original, recording)) { }
}
