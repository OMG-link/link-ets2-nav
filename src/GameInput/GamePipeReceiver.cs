using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LinkEts2Nav.Input;

internal readonly record struct GamePipeMessage
{
    internal const int HeaderSize = 2;
    internal const int MaxMessageSize = 128 * 1024;

    private GamePipeMessage(ReadOnlyMemory<byte> raw) => Raw = raw;

    internal ReadOnlyMemory<byte> Raw { get; }
    internal byte Type => Raw.Span[1];
    internal ReadOnlyMemory<byte> Payload => Raw[HeaderSize..];

    internal static GamePipeMessage Parse(ReadOnlyMemory<byte> raw)
    {
        if (raw.Length < HeaderSize)
            throw new InvalidDataException("The game pipe message header is incomplete.");
        var header = raw.Span;
        if (header[0] != 3)
            throw new InvalidDataException($"Unsupported game pipe protocol version: {header[0]}.");
        if (header[1] is not (0x00 or 0x10 or 0x11 or (>= 0x20 and <= 0x25)))
            throw new InvalidDataException($"Unsupported game pipe message type: {header[1]}.");
        return new(raw);
    }
}

[SupportedOSPlatform("windows")]
internal sealed partial class GamePipeReceiver(string pipeName = "LinkEts2Nav.Game")
{
    private const int ReadChunkSize = 16 * 1024;

    internal async Task RunAsync(
        Action connected, Action disconnected, Action<GamePipeMessage> receive, CancellationToken stopping,
        Action<Exception> reportException)
    {
        try
        {
            var message = new byte[GamePipeMessage.MaxMessageSize];
            while (true)
            {
                stopping.ThrowIfCancellationRequested();
                // An outbound pipe requires WriteAttributes to switch the client to message reads.
                using var pipe = new NamedPipeClientStream(".", pipeName,
                    PipeAccessRights.Read | PipeAccessRights.WriteAttributes, PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Anonymous, HandleInheritability.None);
                await pipe.ConnectAsync(stopping).ConfigureAwait(false);
                try
                {
                    pipe.ReadMode = PipeTransmissionMode.Message;
                }
                catch (IOException error) when (IsDisconnectError(error.HResult))
                {
                    continue;
                }
                stopping.ThrowIfCancellationRequested();
                try
                {
                    connected();
                    await ReadConnectionAsync(pipe, message, receive, stopping).ConfigureAwait(false);
                }
                finally
                {
                    pipe.Dispose();
                    disconnected();
                }
            }
        }
        catch (OperationCanceledException error) when (
            stopping.IsCancellationRequested && error.CancellationToken == stopping)
        {
            // Session shutdown cancels both connection waits and pending reads.
        }
        catch (Exception error)
        {
            reportException(error);
        }
    }

    private async Task ReadConnectionAsync(
        NamedPipeClientStream pipe, byte[] message, Action<GamePipeMessage> receive, CancellationToken stopping)
    {
        var length = 0;
        while (true)
        {
            var available = Math.Min(ReadChunkSize, message.Length - length);
            int read;
            try
            {
                read = await pipe.ReadAsync(message.AsMemory(length, available), stopping).ConfigureAwait(false);
            }
            catch (IOException error) when (IsDisconnectError(error.HResult))
            {
                return;
            }

            if (read == 0 && IsDisconnected(pipe))
                return;

            length += read;
            if (length == GamePipeMessage.MaxMessageSize && !pipe.IsMessageComplete)
                throw new InvalidDataException("The game pipe message exceeds 128 KiB.");

            if (!pipe.IsMessageComplete)
            {
                OnIncompleteMessageRead(length);
                continue;
            }

            receive(GamePipeMessage.Parse(message.AsSpan(0, length).ToArray()));
            length = 0;
        }
    }

    // The integration probe implements this to pause between reads. The application emits no call.
    partial void OnIncompleteMessageRead(int length);

    private static bool IsDisconnected(NamedPipeClientStream pipe)
    {
        // An overlapped EOF can return zero before PipeStream updates IsConnected.
        // A zero-byte message on a live pipe is a malformed header.
        if (!pipe.IsConnected)
            return true;
        if (PeekNamedPipe(pipe.SafePipeHandle, 0, 0, 0, 0, 0))
            return false;
        var error = Marshal.GetHRForLastWin32Error();
        if (IsDisconnectError(error))
            return true;

        throw new IOException("Could not check the game pipe connection.", error);
    }

    private static bool IsDisconnectError(int error) => error is
        unchecked((int)0x8007006D) or // ERROR_BROKEN_PIPE
        unchecked((int)0x800700E8) or // ERROR_NO_DATA
        unchecked((int)0x800700E9);   // ERROR_PIPE_NOT_CONNECTED

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, nint buffer, uint bufferSize,
        nint bytesRead, nint totalBytesAvailable, nint bytesLeftInMessage);
}
