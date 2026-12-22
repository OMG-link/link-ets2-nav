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
    internal const int ReadBlockSize = 8192;
    private const int AnchorSize = 256;

    private readonly string path;
    private readonly Action<string, int, int> reportArchiveMismatch;
    private readonly byte[] buffer = new byte[ReadBlockSize];
    private readonly byte[] firstBytes = new byte[AnchorSize];
    private readonly byte[] lastBytes = new byte[AnchorSize];
    private readonly ArrayBufferWriter<byte> incompleteLine = new();
    private GameLogParser parser = new();
    private FileIdentity? identity;
    private long historyEnd;
    private long position;
    private long anchoredEnd;

    internal GameLogTail(string userDirectory, Action<string, int, int> reportArchiveMismatch)
    {
        path = Path.Combine(userDirectory, "game.log.txt");
        this.reportArchiveMismatch = reportArchiveMismatch;
        try
        {
            // File metadata can mark the history boundary even when the writer holds the log exclusively.
            historyEnd = new FileInfo(path).Length;
            using var initial = OpenLog();
            if (initial is not null)
            {
                historyEnd = RandomAccess.GetLength(initial);
                identity = ReadIdentity(initial);
                CaptureAnchors(initial, historyEnd);
            }
        }
        catch (IOException error) when (IsMissing(error))
        {
            // The log has not been created yet.
        }
        catch (Exception error) when (IsTemporarilyLocked(error))
        {
            // Keep the recorded end so deferred reads still distinguish history from new lines.
        }
    }

    internal GameLogParser Parser => parser;

    internal IReadOnlyList<GameSaveLoaded> ReadNew(Action<GameLogInput> record)
    {
        List<GameSaveLoaded>? events = null;
        try
        {
            using var file = OpenLog();
            if (file is null)
            {
                if (identity.HasValue || historyEnd != 0)
                    Reset(null, record);
                return [];
            }

            var currentIdentity = ReadIdentity(file);
            var end = RandomAccess.GetLength(file);
            if ((identity.HasValue && identity != currentIdentity) ||
                end < Math.Max(historyEnd, position) || !AnchorsMatch(file))
                Reset(currentIdentity, record);
            else
                identity = currentIdentity;

            while (position < end)
            {
                var bytesRead = RandomAccess.Read(file, buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - position)), position);
                if (bytesRead == 0)
                {
                    Reset(null, record);
                    break;
                }

                var bytes = buffer.AsSpan(0, bytesRead);
                var lineStart = 0;
                while (bytes[lineStart..].IndexOf((byte)'\n') is var newline && newline >= 0)
                {
                    var lineEnd = lineStart + newline;
                    incompleteLine.Write(bytes[lineStart..lineEnd]);
                    var line = Encoding.UTF8.GetString(incompleteLine.WrittenSpan).TrimEnd('\r');
                    var history = position + lineEnd < historyEnd;
                    var gameEvent = parser.Parse(line, reportArchiveMismatch);
                    record(new(history ? GameLogInputKind.History : GameLogInputKind.NewLine, line));
                    if (gameEvent.HasValue && !history)
                        (events ??= []).Add(gameEvent.Value);
                    incompleteLine.Clear();
                    lineStart = lineEnd + 1;
                }
                incompleteLine.Write(bytes[lineStart..]);
                position += bytesRead;
            }

            if (position != anchoredEnd)
                CaptureAnchors(file, position);
        }
        catch (Exception error) when (IsTemporarilyLocked(error))
        {
            // Keep completed blocks, including buffered line bytes and any events already parsed.
        }

        return events is null ? [] : events;
    }

    private SafeFileHandle? OpenLog()
    {
        try
        {
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException error) when (IsMissing(error))
        {
            return null;
        }
    }

    private static bool IsMissing(IOException error) => error is FileNotFoundException or DirectoryNotFoundException;

    private static bool IsTemporarilyLocked(Exception error) => error switch
    {
        IOException => error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021),
        Win32Exception native => native.NativeErrorCode is 32 or 33,
        _ => false
    };

    private void Reset(FileIdentity? fileIdentity, Action<GameLogInput> record)
    {
        identity = fileIdentity;
        parser = new();
        historyEnd = position = anchoredEnd = 0;
        incompleteLine.Clear();
        record(new(GameLogInputKind.Reset));
    }

    private void CaptureAnchors(SafeFileHandle file, long end)
    {
        var length = (int)Math.Min(AnchorSize, end);
        Span<byte> first = stackalloc byte[length];
        Span<byte> last = stackalloc byte[length];
        if (ReadAvailable(file, first, 0) != length || ReadAvailable(file, last, end - length) != length)
            return;

        // Replace both anchors only after both reads succeed.
        first.CopyTo(firstBytes);
        last.CopyTo(lastBytes);
        anchoredEnd = end;
    }

    private bool AnchorsMatch(SafeFileHandle file)
    {
        // Length alone misses a truncate followed by a rewrite before the next plugin frame.
        var length = (int)Math.Min(AnchorSize, anchoredEnd);
        Span<byte> probe = stackalloc byte[length];
        return Matches(file, probe, firstBytes.AsSpan(0, length), 0) &&
            Matches(file, probe, lastBytes.AsSpan(0, length), anchoredEnd - length);
    }

    private static bool Matches(SafeFileHandle file, Span<byte> probe, ReadOnlySpan<byte> expected, long offset) =>
        ReadAvailable(file, probe, offset) == expected.Length && probe.SequenceEqual(expected);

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
