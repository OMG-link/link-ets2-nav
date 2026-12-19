namespace LinkEts2Nav.Replay;

/// <summary>Saving the replay failed. Recording can continue.</summary>
public sealed class ReplaySaveException : Exception
{
    internal ReplaySaveException(string message, Exception? cause = null) : base(message, cause) { }
}
