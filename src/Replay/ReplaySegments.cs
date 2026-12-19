using LinkEts2Nav.Shared;

namespace LinkEts2Nav.Replay;

// All accesses, including export, are serialized by ReplayRecorder.
internal sealed class ReplaySegments
{
    private sealed class Segment(string path, Stream file)
    {
        internal readonly string Path = path;
        internal readonly Stream File = file;
        internal long Complete;
    }

    // History shares the retention budget. Only this session's streams participate in export.
    private readonly Queue<FileInfo> history = new();
    private readonly Queue<Segment> parts = new();
    private readonly StorageWarning cleanupWarning = new("旧回放");
    private readonly string directory;
    private readonly Guid session;
    private readonly int budget;
    private readonly Func<string, Stream> create;
    private Segment? current;
    private long nextPart;
    private long groupStart;
    private long sequence;
    private long? pendingFrame;
    private bool needsKeyframe = true;

    internal ReplaySegments(string directory, Guid session, int budget, Func<string, Stream>? create)
    {
        this.directory = directory;
        this.session = session;
        this.budget = budget;
        this.create = create ?? Open;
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

    internal bool HasRecords => parts.Any(part => part.Complete > 0);

    internal bool Write(long frame, ReplayRecord record)
    {
        var keyframe = record.Kind == RecordKind.Keyframe;
        if (!keyframe && needsKeyframe) return false;
        if (pendingFrame is { } pending && !needsKeyframe && (frame != pending || keyframe))
            throw new InvalidOperationException($"第 {pending} 帧尚未结束。");

        try
        {
            var limit = budget / 5;
            var size = record.Size + (keyframe ? 0 : current!.File.Length - groupStart);
            if (size > limit)
                throw new InvalidOperationException(
                    $"回放第 {frame} 帧所在组预计占用 {size} 字节，超过单组上限 {limit} 字节。");

            if (keyframe)
            {
                // Discard an incomplete input frame or a partial write before starting a new group.
                if (current is not null && current.File.Length != current.Complete)
                    current.File.SetLength(current.Complete);
                if (current is null || current.Complete > limit)
                    OpenNextSegment();
                groupStart = current!.Complete;
            }

            var file = current!.File;
            var firstKeyframe = keyframe && current.Complete == 0;
            file.Position = file.Length;
            record.Write(file, session, sequence + 1, frame);
            sequence++;
            needsKeyframe = false;
            if (record.Kind == RecordKind.Input)
                pendingFrame = frame;
            else
            {
                current.Complete = file.Position;
                pendingFrame = null;
                if (firstKeyframe) TrimClosedSegments();
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Even if the disk recovers immediately, Main must not seal a frame with missing inputs.
            needsKeyframe = true;
            throw;
        }
    }

    private void OpenNextSegment()
    {
        var path = Path.Combine(directory, SegmentName(nextPart));
        current = new Segment(path, create(path));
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
            cleanupWarning.Report($"清理旧分片失败，将在下次新建分片时重试。{error.Message}");
        }
    }

    internal void CopyTo(Stream destination)
    {
        var buffer = new byte[64 * 1024];
        foreach (var part in parts)
        {
            part.File.Position = 0;
            var left = part.Complete;
            while (left > 0)
            {
                var count = (int)Math.Min(left, buffer.Length);
                part.File.ReadExactly(buffer.AsSpan(0, count));
                destination.Write(buffer.AsSpan(0, count));
                left -= count;
            }
        }
    }

    internal void Close()
    {
        Exception? failure = null;
        foreach (var part in parts)
        {
            try { part.File.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failure ??= error; }
        }
        if (failure is not null) throw failure;
    }
}
