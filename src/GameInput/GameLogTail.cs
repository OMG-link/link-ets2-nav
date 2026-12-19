using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LinkEts2Nav.Input;

[SupportedOSPlatform("windows")]
internal sealed class GameLogTail
{
    private const int AnchorSize = 256;
    private readonly string path;
    private readonly byte[] buffer = new byte[8192];
    private readonly byte[] firstBytes = new byte[AnchorSize];
    private readonly byte[] lastBytes = new byte[AnchorSize];
    private readonly ArrayBufferWriter<byte> incompleteLine = new();
    private GameLogParser parser = new();
    private FileIdentity? identity;
    private long historyEnd;
    private long position;
    private long anchoredEnd;
    private int firstCount;
    private int lastCount;

    internal GameLogTail(string userDirectory)
    {
        path = Path.Combine(userDirectory, "game.log.txt");
        if (!TryOpen(out var initial))
        {
            // Even with an exclusive writer, file metadata can mark the history boundary.
            try { anchoredEnd = historyEnd = new FileInfo(path).Length; }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            return;
        }
        using (initial)
        {
            if (initial is null)
                return;
            identity = ReadIdentity(initial);
            historyEnd = RandomAccess.GetLength(initial);
            CaptureAnchors(initial, historyEnd);
        }
    }

    internal GameLogConfiguration Snapshot() => parser.Snapshot();

    internal IReadOnlyList<GameSaveLoaded> ReadNew()
    {
        if (!TryOpen(out var file))
            return [];

        using (file)
        {
            if (file is null)
            {
                if (identity.HasValue || anchoredEnd != 0)
                    Reset(null);
                return [];
            }

            var currentIdentity = ReadIdentity(file);
            var end = RandomAccess.GetLength(file);
            if ((identity.HasValue && identity != currentIdentity) || end < anchoredEnd || !AnchorsMatch(file))
                Reset(currentIdentity);
            else
                identity = currentIdentity;

            List<GameSaveLoaded>? events = null;
            var previousPosition = position;
            while (position < end)
            {
                var bytesRead = RandomAccess.Read(file, buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - position)), position);
                if (bytesRead == 0)
                {
                    Reset(null);
                    return [];
                }

                var bytes = buffer.AsSpan(0, bytesRead);
                var lineStart = 0;
                while (bytes[lineStart..].IndexOf((byte)'\n') is var newline && newline >= 0)
                {
                    var lineEnd = lineStart + newline;
                    incompleteLine.Write(bytes[lineStart..lineEnd]);
                    var line = Encoding.UTF8.GetString(incompleteLine.WrittenSpan).TrimEnd('\r');
                    var gameEvent = parser.Parse(line);
                    if (gameEvent.HasValue && position + lineEnd >= historyEnd)
                        (events ??= []).Add(gameEvent.Value);
                    incompleteLine.Clear();
                    lineStart = lineEnd + 1;
                }
                incompleteLine.Write(bytes[lineStart..]);
                position += bytesRead;
            }

            if (position != previousPosition)
                CaptureAnchors(file, position);

            return events is null ? [] : events;
        }
    }

    private bool TryOpen(out SafeFileHandle? file)
    {
        try
        {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            file = null;
            return true;
        }
        catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            // A writer may briefly hold the path or a byte range exclusively during replacement.
            file = null;
            return false;
        }
    }

    private void Reset(FileIdentity? fileIdentity)
    {
        identity = fileIdentity;
        parser = new();
        historyEnd = position = anchoredEnd = 0;
        firstCount = lastCount = 0;
        incompleteLine.Clear();
    }

    private void CaptureAnchors(SafeFileHandle file, long end)
    {
        anchoredEnd = end;
        var length = (int)Math.Min(AnchorSize, end);
        firstCount = ReadAvailable(file, firstBytes.AsSpan(0, length), 0);
        lastCount = ReadAvailable(file, lastBytes.AsSpan(0, length), end - length);
    }

    private bool AnchorsMatch(SafeFileHandle file)
    {
        // Length alone misses a truncate followed by a rewrite before the next plugin frame.
        Span<byte> probe = stackalloc byte[AnchorSize];
        return Matches(file, probe, firstBytes.AsSpan(0, firstCount), 0) &&
            Matches(file, probe, lastBytes.AsSpan(0, lastCount), anchoredEnd - Math.Min(AnchorSize, anchoredEnd));
    }

    private static bool Matches(SafeFileHandle file, Span<byte> probe, ReadOnlySpan<byte> expected, long offset)
    {
        var slice = probe[..expected.Length];
        return ReadAvailable(file, slice, offset) == expected.Length && slice.SequenceEqual(expected);
    }

    private static int ReadAvailable(SafeFileHandle file, Span<byte> bytes, long offset)
    {
        var read = 0;
        while (read < bytes.Length)
        {
            var count = RandomAccess.Read(file, bytes[read..], offset + read);
            if (count == 0)
                break;
            read += count;
        }
        return read;
    }

    private static FileIdentity ReadIdentity(SafeFileHandle file)
    {
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandleEx(file, fileIdInfo, out var identity, (uint)Marshal.SizeOf<FileIdentity>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return identity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out FileIdentity information, uint size);
}
