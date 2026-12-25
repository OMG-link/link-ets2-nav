using System.Reflection;
using System.Runtime.CompilerServices;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Replay;

namespace Replay.Tests;

internal static class RecorderTestTools
{
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    internal static readonly byte[] Value = [0x00, 0x1e, 0xff, 0x0a];
    internal static ReplayFile[] ReadSaved(string path) =>
        ReplayFile.Read(Path.Combine(path, ReplayRecorder.ReplayFileName));

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern ReplayRecorder CreateRecorder(Guid session, Func<long> frame, IReplayStorage storage, IModuleLogger log);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OpenNextSegment")]
    private static extern void OpenNextSegment(ReplaySegments segments);

    internal static ReplayRecorder WithStream(string directory, Stream stream, Func<long>? frame = null,
        long budget = 50_000, IModuleLogger? log = null)
    {
        // Let the rolling store register its first segment. Replace only its empty file so
        // writes, flushes, export, retention and shutdown all use the real storage logic.
        log ??= new ReplayTestDiagnostics();
        var segments = new ReplaySegments(directory, budget, log);
        OpenNextSegment(segments);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var part = typeof(ReplaySegments).GetField("current", flags)!.GetValue(segments)!;
        var file = part.GetType().GetField("File", flags)!;
        var empty = Assert.IsType<FileStream>(file.GetValue(part));
        var path = empty.Name;
        empty.Dispose();
        File.Delete(path);
        file.SetValue(part, stream);
        return CreateRecorder(Guid.NewGuid(), frame ?? (() => 0), segments, log);
    }

    internal static void Key(this ReplayRecorder recorder, string name = "Driver") =>
        recorder.SaveKeyframe([(name, Value)]);

    internal static IEnumerable<string> Modules(ReplayFile[] records) =>
        records.SelectMany(record => record.Entries.Select(entry => entry.Module));

    internal sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("replay-test-");
        internal string Path => directory.FullName;
        internal string At(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose() => directory.Delete(recursive: true);
    }

    internal sealed class Pause : IDisposable
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new();
        internal Task Entered => entered.Task.WaitAsync(TestTimeout);
        internal void Unblock() => release.Set();

        internal void Wait()
        {
            entered.TrySetResult();
            if (!release.Wait(TestTimeout))
                throw new TimeoutException("The test did not release the paused operation.");
        }

        public void Dispose()
        {
            Unblock();
            release.Dispose();
        }
    }

    internal delegate void WriteCheck(ReadOnlySpan<byte> bytes);

    internal sealed class ControlledStream : MemoryStream
    {
        internal WriteCheck? BeforeWrite { get; set; }
        internal Action? BeforeRead { get; set; }
        internal Action? BeforeFlush { get; set; }
        internal Action? AfterClose { get; set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!buffer.IsEmpty)
                BeforeWrite?.Invoke(buffer);
            base.Write(buffer);
        }

        public override int Read(Span<byte> buffer)
        {
            BeforeRead?.Invoke();
            return base.Read(buffer);
        }

        public override void Flush()
        {
            BeforeFlush?.Invoke();
            base.Flush();
        }

        public override void Close()
        {
            base.Close();
            AfterClose?.Invoke();
        }
    }
}
