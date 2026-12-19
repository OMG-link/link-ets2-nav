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

    private readonly Queue<Segment> parts = new();
    private readonly string directory;
    private readonly Guid session;
    private readonly int budget;
    private readonly Func<string, Stream> create;
    private Segment? current;
    private int nextPart;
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
        Directory.CreateDirectory(directory);
        BackUpPreviousSession(directory);
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, bufferSize: 1);

    private static IEnumerable<string> SegmentPaths(string directory) =>
        Directory.EnumerateFiles(directory, "part-*.lnr")
            .Where(path => Path.GetFileName(path) is { Length: 17 } name &&
                name.AsSpan(5, 8).IndexOfAnyExceptInRange('0', '9') < 0);

    private static void BackUpPreviousSession(string directory)
    {
        // Only rotate our own numbered files. Leave exported folders and unrelated files alone.
        var names = SegmentPaths(directory).Order(StringComparer.Ordinal).ToArray();
        if (names.Length == 0) return;

        var previous = Path.Combine(directory, "previous");
        var hasData = names.Any(path => new FileInfo(path).Length > 0);
        if (hasData)
        {
            Directory.CreateDirectory(previous);
            foreach (var old in SegmentPaths(previous))
                File.Delete(old);
        }
        foreach (var name in names)
        {
            if (new FileInfo(name).Length == 0) File.Delete(name);
            else File.Move(name, Path.Combine(previous, Path.GetFileName(name)));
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
        // This budget covers closed segments. Only an incoming keyframe can trigger eviction.
        var retained = parts.Sum(part => part.Complete);
        while (retained > budget)
        {
            var old = parts.Peek();
            File.Delete(old.Path);
            parts.Dequeue();
            retained -= old.Complete;
            old.File.Dispose();
        }

        var path = Path.Combine(directory, $"part-{nextPart:D8}.lnr");
        current = new Segment(path, create(path));
        parts.Enqueue(current);
        nextPart++;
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
