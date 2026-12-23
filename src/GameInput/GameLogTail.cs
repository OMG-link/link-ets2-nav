using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LinkEts2Nav.Input;

[SupportedOSPlatform("windows")]
internal sealed partial class GameLogTail(string userDirectory)
{
    internal const int ReadBlockSize = 8192;
    private const int AnchorSize = 256;

    private readonly string path = Path.Combine(userDirectory, "game.log.txt");
    private readonly byte[] buffer = new byte[ReadBlockSize];
    private readonly byte[] firstBytes = new byte[AnchorSize];
    private readonly byte[] lastBytes = new byte[AnchorSize];
    private readonly ArrayBufferWriter<byte> incompleteLine = new();
    private FileIdentity? identity;
    private bool historyEstablished;
    private long historyEnd;
    private long position;
    private long anchoredEnd;

    internal IReadOnlyList<GameLogInput> ReadNew()
    {
        BeforeReading();
        List<GameLogInput> records = [];
        try
        {
            using var file = OpenLog();
            if (file is null)
            {
                if (identity.HasValue || historyEnd != 0)
                    Reset(null, records);
                return records;
            }

            var currentIdentity = ReadIdentity(file);
            var end = RandomAccess.GetLength(file);
            if ((identity.HasValue && identity != currentIdentity) ||
                end < Math.Max(historyEnd, position) || !AnchorsMatch(file))
                Reset(currentIdentity, records);
            else if (historyEstablished)
                identity = currentIdentity;

            if (!historyEstablished && end == 0)
            {
                historyEstablished = true;
                identity = currentIdentity;
            }
            while (position < end)
            {
                int bytesRead;
                try
                {
                    bytesRead = RandomAccess.Read(file, buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - position)), position);
                }
                catch (Exception error) when (IsTemporarilyLocked(error))
                {
                    // Keep anchors for the part already read, even if a later block is locked.
                    break;
                }
                if (bytesRead == 0)
                {
                    if (historyEstablished)
                        Reset(null, records);
                    break;
                }

                if (!historyEstablished)
                {
                    // A fully locked first read has no history boundary yet.
                    historyEstablished = true;
                    historyEnd = end;
                    identity = currentIdentity;
                }
                var bytes = buffer.AsSpan(0, bytesRead);
                var lineStart = 0;
                while (bytes[lineStart..].IndexOf((byte)'\n') is var newline && newline >= 0)
                {
                    var lineEnd = lineStart + newline;
                    incompleteLine.Write(bytes[lineStart..lineEnd]);
                    var line = Encoding.UTF8.GetString(incompleteLine.WrittenSpan).TrimEnd('\r');
                    var history = position + lineEnd < historyEnd;
                    records.Add(new(history ? GameLogInputKind.History : GameLogInputKind.NewLine, line));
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
            // Keep completed blocks and any buffered line bytes.
        }

        return records;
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

    private void Reset(FileIdentity? fileIdentity, List<GameLogInput> records)
    {
        identity = fileIdentity;
        historyEnd = position = anchoredEnd = 0;
        incompleteLine.Clear();
        records.Add(new(GameLogInputKind.Reset));
    }

    partial void BeforeReading();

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
