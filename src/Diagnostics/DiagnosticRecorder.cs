using System.Text.Json;

namespace LinkEts2Nav.Diagnostics;

public sealed class DiagnosticRecorder
{
    internal const int ReplayCapacity = 100_000_000;
    internal const string DiagnosticFileName = "diagnostics.log";
    internal const string RingFileName = "replay.ring";
    internal const string ReplayFileName = "replay.log";
    internal const string CommentFileName = "comment.txt";
    private const int Stopping = int.MinValue;

    private static readonly AsyncLocal<bool> InCallback = new();
    private static readonly object ReportedCallbackError = new();

    private readonly object diagnosticLock = new();
    private readonly object fileLock = new();
    private readonly List<Action<string, JsonElement>> callbacks = [];
    private readonly Stream diagnosticFile;
    private readonly Stream ringFile;
    private readonly ReplayRing ring;
    private readonly int capacity;
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string?> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long[] errors = new long[Enum.GetValues<Failure>().Length];

    // The high bit closes admission. The remaining bits count calls still in flight.
    private int admissions;
    private int saving;
    private long sequence;
    private long? incompleteDiagnosticOffset;

    internal DiagnosticRecorder(Stream diagnosticFile, Stream ringFile, int capacity)
    {
        this.diagnosticFile = diagnosticFile;
        this.ringFile = ringFile;
        this.capacity = capacity;
        ring = new ReplayRing(ringFile, capacity);
    }

    private DiagnosticRecorder(string directory)
    {
        capacity = ReplayCapacity;
        lock (fileLock)
        {
            Directory.CreateDirectory(directory);
            diagnosticFile = OpenSessionFile(directory, DiagnosticFileName);
            try
            {
                ringFile = OpenSessionFile(directory, RingFileName);
            }
            catch
            {
                Close(diagnosticFile);
                throw;
            }
            ring = new ReplayRing(ringFile, capacity);
        }
    }

    public static DiagnosticRecorder Start(string directory) => new(directory);

    private static FileStream OpenSessionFile(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                throw new IOException("录制文件路径指向目录。");
            if (new FileInfo(path).Length > 0)
                File.Move(path, path + ".bak", overwrite: true);
        }
        catch (FileNotFoundException)
        {
            // The first session has no file to back up.
        }

        return new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);
    }

    public string? Stop()
    {
        RejectCallbackRequest();
        var previous = Interlocked.Or(ref admissions, Stopping);
        if (previous < 0)
            return stopped.Task.GetAwaiter().GetResult();

        try
        {
            if (previous > 0)
                drained.Task.GetAwaiter().GetResult();

            lock (diagnosticLock)
            lock (fileLock)
            {
                callbacks.Clear();
                try
                {
                    Close(diagnosticFile);
                }
                finally
                {
                    Close(ringFile);
                }
            }

            var summary = string.Join(Environment.NewLine, Enum.GetValues<Failure>()
                .Select(failure => (Failure: failure, Count: Interlocked.Read(ref errors[(int)failure])))
                .Where(entry => entry.Count != 0)
                .Select(entry => $"{Describe(entry.Failure)}（{entry.Count} 次）"));
            var result = summary.Length == 0 ? null : summary;
            stopped.SetResult(result);
            return result;
        }
        catch (Exception error)
        {
            stopped.SetException(error);
            throw;
        }
    }

    /// <param name="callback">
    /// The submitting thread invokes this callback under the diagnostic lock.
    /// It must return quickly and synchronously without waiting for threads,
    /// locks, tasks, signals, or conditions. Do not use async void.
    /// Neither the callback nor any work it starts, including error handling,
    /// may submit diagnostics or state, save a replay, or suppress execution
    /// context flow to bypass these restrictions.
    /// </param>
    public void Subscribe(Action<string, JsonElement> callback)
    {
        Admit();
        try
        {
            ArgumentNullException.ThrowIfNull(callback);
            lock (diagnosticLock)
                callbacks.Add(callback);
        }
        finally
        {
            Release();
        }
    }

    /// <exception cref="FatalDiagnosticException">
    /// The recorder could not record its own failure. Perform essential cleanup
    /// and rethrow unchanged through every layer. Main must stop the plugin on
    /// the main thread and forward this exception there from other thread
    /// boundaries. Never swallow it or convert it to false, a replay save
    /// failure, or a callback error.
    /// </exception>
    public bool RecordDiagnostic(string module, JsonElement content) =>
        Record(RecordKind.Diagnostic, module, content);

    /// <exception cref="FatalDiagnosticException">
    /// The recorder could not record its own failure. Perform essential cleanup
    /// and rethrow unchanged through every layer. Main must stop the plugin on
    /// the main thread and forward this exception there from other thread
    /// boundaries. Never swallow it or convert it to false, a replay save
    /// failure, or a callback error.
    /// </exception>
    public bool RecordState(string module, JsonElement state) => Record(RecordKind.State, module, state);

    private bool Record(RecordKind kind, string module, JsonElement content)
    {
        RejectCallbackRequest();
        Admit();
        try
        {
            ArgumentNullException.ThrowIfNull(module);
            var frame = new RecordFrame(kind, DateTimeOffset.UtcNow, module, content);
            var failure = kind == RecordKind.Diagnostic
                ? WriteDiagnostic(frame, module, content)
                : WriteState(frame);
            if (failure is null)
                return true;

            RecordModuleException(module, kind == RecordKind.Diagnostic ? "提交诊断" : "提交状态", failure);
            return false;
        }
        finally
        {
            Release();
        }
    }

    private WriteFailure? WriteDiagnostic(RecordFrame frame, string module, JsonElement content)
    {
        lock (diagnosticLock)
        {
            WriteFailure? failure;
            lock (fileLock)
            {
                frame.SetSequence(++sequence);
                try
                {
                    AppendDiagnostic(frame);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    return new WriteFailure(Failure.DiagnosticWrite, "诊断文件写入失败，滚动回放漏记本条诊断。", error);
                }

                failure = WriteRing(frame, "诊断");
            }

            if (failure is null && callbacks.Count != 0)
                Notify(module, content.Clone());
            return failure;
        }
    }

    private void AppendDiagnostic(RecordFrame frame)
    {
        if (incompleteDiagnosticOffset is { } offset)
        {
            diagnosticFile.SetLength(offset);
            incompleteDiagnosticOffset = null;
        }

        diagnosticFile.Position = diagnosticFile.Length;
        incompleteDiagnosticOffset = diagnosticFile.Position;
        frame.WriteTo(diagnosticFile);
        incompleteDiagnosticOffset = null;
        diagnosticFile.Flush();
    }

    private WriteFailure? WriteState(RecordFrame frame)
    {
        if (frame.Length > capacity)
            return Oversize(frame, "状态");

        lock (fileLock)
        {
            frame.SetSequence(++sequence);
            return WriteRing(frame, "状态");
        }
    }

    private WriteFailure? WriteRing(RecordFrame frame, string type)
    {
        if (frame.Length > capacity)
            return Oversize(frame, type);

        try
        {
            ring.Append(frame);
            return null;
        }
        catch (Exception error) when (IsFileError(error))
        {
            var operation = error is ReplayRing.ClearFailure ? "旧回放记录清零失败" : "滚动回放写入失败";
            return new WriteFailure(Failure.ReplayWrite, $"{operation}，漏记本条{type}。", error);
        }
    }

    private WriteFailure Oversize(RecordFrame frame, string type) =>
        new(Failure.Oversize, $"滚动回放漏记本条{type}，需要 {frame.Length} 字节，上限为 {capacity} 字节。");

    private void Notify(string module, JsonElement content)
    {
        var count = callbacks.Count;
        for (var index = 0; index < count; index++)
        {
            var previous = InCallback.Value;
            InCallback.Value = true;
            try
            {
                callbacks[index](module, content);
            }
            catch (Exception error) when (error is not FatalDiagnosticException)
            {
                if (!error.Data.Contains(ReportedCallbackError))
                    Count(Failure.Callback);
            }
            finally
            {
                InCallback.Value = previous;
            }
        }
    }

    /// <exception cref="FatalDiagnosticException">
    /// The recorder could not record its own failure. Perform essential cleanup
    /// and rethrow unchanged through every layer. Main must stop the plugin on
    /// the main thread and forward this exception there from other thread
    /// boundaries. Never swallow it or convert it to false, a replay save
    /// failure, or a callback error.
    /// </exception>
    internal void RecordModuleException(string module, string operation, WriteFailure original)
    {
        Count(original.Kind);
        const string source = "Diagnostics";
        var content = JsonSerializer.SerializeToElement(new
        {
            module = Limit(module, 128),
            operation,
            reason = original.Message,
            detail = Limit(original.InnerException?.Message ?? "", 256)
        });
        var frame = new RecordFrame(RecordKind.Diagnostic, DateTimeOffset.UtcNow, source, content);
        var failure = frame.Length > capacity ? Oversize(frame, "诊断") : WriteDiagnostic(frame, source, content);
        if (failure is null)
            return;

        Count(failure.Kind);
        throw new FatalDiagnosticException(original, failure);
    }

    /// <exception cref="ReplaySaveException">The replay could not be saved.</exception>
    /// <exception cref="FatalDiagnosticException">
    /// The recorder could not record its own failure. Perform essential cleanup
    /// and rethrow unchanged through every layer. Main must stop the plugin on
    /// the main thread and forward this exception there from other thread
    /// boundaries. Never swallow it or convert it to false, a replay save
    /// failure, or a callback error.
    /// </exception>
    public void SaveReplay(string directory, string? comment)
    {
        RejectCallbackRequest();
        Admit();
        try
        {
            if (Interlocked.CompareExchange(ref saving, 1, 0) != 0)
                throw new ReplaySaveException("已有回放正在保存。");

            try
            {
                if (comment?.Length > 4000)
                    throw new ReplaySaveException("回放备注最多可输入 4,000 个字符。");

                WriteFailure? failure;
                lock (fileLock)
                    failure = Export(directory, comment);

                if (failure is not null)
                {
                    RecordModuleException("Ui", "保存回放", failure);
                    throw new ReplaySaveException("保存回放失败。", failure);
                }
            }
            finally
            {
                Volatile.Write(ref saving, 0);
            }
        }
        finally
        {
            Release();
        }
    }

    private WriteFailure? Export(string directory, string? comment)
    {
        if (!ring.HasRecords)
            throw new ReplaySaveException("当前会话没有可保存的回放。");

        string target;
        try
        {
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new ReplaySaveException("回放保存路径无效。", error);
        }

        if (Path.Exists(target))
            throw new ReplaySaveException("回放保存路径已存在。");

        var parent = Path.GetDirectoryName(target)
            ?? throw new ReplaySaveException("回放保存路径无效。");
        var temporary = Path.Combine(parent, $".replay-{Guid.NewGuid():N}");
        var replayPath = Path.Combine(temporary, ReplayFileName);
        var commentPath = Path.Combine(temporary, CommentFileName);
        var created = false;
        try
        {
            if (!Directory.Exists(parent))
                throw new DirectoryNotFoundException("回放副本的上级目录不存在。");

            Directory.CreateDirectory(temporary);
            created = true;
            using (var destination = new FileStream(replayPath, FileMode.CreateNew, FileAccess.Write))
                ring.CopyTo(destination);
            if (comment is not null)
                File.WriteAllText(commentPath, comment);
            try
            {
                Directory.Move(temporary, target);
            }
            catch (IOException error) when (Path.Exists(target))
            {
                throw new ReplaySaveException("回放保存路径已存在。", error);
            }

            created = false;
            return null;
        }
        catch (Exception error) when (IsFileError(error))
        {
            return new WriteFailure(Failure.ExportWrite, "回放副本写入失败。", error);
        }
        finally
        {
            if (created)
            {
                try
                {
                    File.Delete(replayPath);
                    File.Delete(commentPath);
                    Directory.Delete(temporary);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    Count(Failure.ExportCleanup);
                }
            }
        }
    }

    private void RejectCallbackRequest()
    {
        if (!InCallback.Value)
            return;

        Count(Failure.Callback);
        var error = new InvalidOperationException("诊断回调不得提交记录、保存回放或停止录制。");
        error.Data[ReportedCallbackError] = true;
        throw error;
    }

    private void Admit()
    {
        int current;
        do
        {
            current = Volatile.Read(ref admissions);
            if (current < 0)
                throw new InvalidOperationException("诊断与录制会话已停止接收请求。");
        }
        while (Interlocked.CompareExchange(ref admissions, current + 1, current) != current);
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref admissions) == Stopping)
            drained.SetResult();
    }

    private void Close(Stream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception error) when (IsFileError(error))
        {
            Count(Failure.Close);
        }
    }

    private void Count(Failure failure) => Interlocked.Increment(ref errors[(int)failure]);

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;
    private static string Limit(string text, int length) => text.Length <= length ? text : text[..length];

    private static string Describe(Failure failure) => failure switch
    {
        Failure.Oversize => "记录超出回放大小上限",
        Failure.DiagnosticWrite => "诊断文件写入失败",
        Failure.ReplayWrite => "滚动回放写入失败",
        Failure.ExportWrite => "回放副本写入失败",
        Failure.ExportCleanup => "回放临时目录清理失败",
        Failure.Callback => "诊断回调错误",
        Failure.Close => "录制文件关闭失败",
        _ => throw new ArgumentOutOfRangeException(nameof(failure))
    };

    internal enum Failure { Oversize, DiagnosticWrite, ReplayWrite, ExportWrite, ExportCleanup, Callback, Close }

    internal sealed class WriteFailure(Failure kind, string message, Exception? error = null)
        : IOException(message, error)
    {
        internal Failure Kind { get; } = kind;
    }
}
