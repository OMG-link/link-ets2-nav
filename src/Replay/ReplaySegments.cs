using System.Runtime.ExceptionServices;
using LinkEts2Nav.Diagnostics;

namespace LinkEts2Nav.Replay;

// All accesses, including export, are serialized by ReplayRecorder.
internal sealed class ReplaySegments : IReplayStorage
{
    private const int SegmentBudgetBytes = 20_000_000;

    private sealed class Segment(string path, Stream file)
    {
        internal readonly string Path = path;
        internal readonly Stream File = file;
        internal long Complete;
    }

    // History shares the retention budget. Only this session's streams participate in export.
    private readonly Queue<FileInfo> history = new();
    private readonly Queue<Segment> parts = new();
    private readonly IModuleLogger log;
    private bool cleanupReported;
    private readonly string directory;
    private readonly long budget;
    private Segment? current;
    private long nextPart;

    internal ReplaySegments(string directory, long budget, IModuleLogger log)
    {
        this.log = log;
        this.directory = directory;
        this.budget = budget;
        var folder = Directory.CreateDirectory(directory);
        foreach (var (number, file) in ExistingSegments(folder).OrderBy(item => item.Number))
        {
            history.Enqueue(file);
            nextPart = number + 1;
        }
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, bufferSize: 1);

    private static string SegmentName(long number) => $"part-{number:D8}.lnr";

    private static IEnumerable<(long Number, FileInfo File)> ExistingSegments(DirectoryInfo folder)
    {
        foreach (var file in folder.EnumerateFiles("part-*.lnr"))
        {
            var name = file.Name;
            if (name.Length >= 17 && long.TryParse(name.AsSpan(5..^4), out var number) &&
                number >= 0 && name == SegmentName(number))
                yield return (number, file);
        }
    }

    bool IReplayStorage.HasRecords => parts.Any(part => part.Complete > 0);

    bool IReplayStorage.Append(long firstFrame, ReadOnlySpan<byte> unit)
    {
        if (current is null || current.Complete > SegmentBudgetBytes)
            OpenNextSegment();

        var part = current!;
        var firstUnit = part.Complete == 0;
        part.File.Position = part.Complete;
        part.File.Write(unit);
        part.File.Flush();
        part.Complete += unit.Length;
        if (firstUnit) TrimClosedSegments();
        return true;
    }

    private void OpenNextSegment()
    {
        var path = Path.Combine(directory, SegmentName(nextPart));
        current = new Segment(path, Open(path));
        parts.Enqueue(current);
        nextPart++;
    }

    private void TrimClosedSegments()
    {
        try
        {
            var retained = history.Sum(file => file.Length) + parts.Sum(part => part.Complete) - current!.Complete;
            while (retained > budget)
            {
                if (history.TryPeek(out var file))
                {
                    var length = file.Length;
                    file.Delete();
                    history.Dequeue();
                    retained -= length;
                }
                else
                {
                    var old = parts.Peek();
                    File.Delete(old.Path);
                    parts.Dequeue();
                    retained -= old.Complete;
                    old.File.Dispose();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Leave the oldest undeleted segment at the head. Never sacrifice newer data instead.
            if (cleanupReported) return;
            cleanupReported = true;
            log.Write(DiagnosticLevel.Warning, "清理旧回放分片失败，将在下次新建分片时重试。{Reason}", error.Message);
        }
    }

    void IReplayStorage.CopyTo(Stream destination)
    {
        var buffer = new byte[64 * 1024];
        foreach (var part in parts)
            CopyPrefix(part.File, part.Complete, destination, buffer);
    }

    internal static void CopyPrefix(Stream source, long length, Stream destination, Span<byte> buffer)
    {
        source.Position = 0;
        while (length > 0)
        {
            var count = (int)Math.Min(length, buffer.Length);
            source.ReadExactly(buffer[..count]);
            destination.Write(buffer[..count]);
            length -= count;
        }
    }

    void IReplayStorage.Close()
    {
        ExceptionDispatchInfo? failure = null;
        foreach (var part in parts)
        {
            try { part.File.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
        }
        failure?.Throw();
    }
}
