using LinkEts2Nav.Replay;

namespace Replay.Tests;

internal static class RecorderTestTools
{
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    internal static readonly byte[] Value = [0x00, 0x1e, 0xff, 0x0a];
    internal static ReplayFile[] ReadSaved(string path) =>
        ReplayFile.Read(Path.Combine(path, ReplayRecorder.ReplayFileName));

    internal static ReplayRecorder WithStream(string directory, Stream stream, Func<long>? frame = null) =>
        new(directory, Guid.NewGuid(), frame ?? (() => 0), 50000, _ => stream);

    internal static void Key(this ReplayRecorder recorder, string name = "Main") =>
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
