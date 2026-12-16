using System.Globalization;
using System.Text;
using System.Text.Json;
using LinkEts2Nav.Diagnostics;

namespace Diagnostics.Tests;

internal static class RecorderTestTools
{
    internal static readonly JsonElement Value = JsonSerializer.SerializeToElement(new { field = "内容" });
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    internal static JsonElement Payload(int bytes, string module, RecordKind kind = RecordKind.State)
    {
        var empty = JsonSerializer.SerializeToElement("");
        var overhead = new RecordFrame(kind, DateTimeOffset.UtcNow, module, empty).Length;
        return JsonSerializer.SerializeToElement(new string('a', checked((int)(bytes - overhead))));
    }

    internal static JsonElement[] ReadSaved(string path) =>
        ReadFrames(File.ReadAllBytes(Path.Combine(path, DiagnosticRecorder.ReplayFileName)));

    internal static JsonElement[] ReadFrames(byte[] bytes)
    {
        var records = new List<JsonElement>();
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (bytes[offset] != RecordFrame.Marker)
                throw new InvalidDataException("Missing record marker.");

            var length = int.Parse(Encoding.ASCII.GetString(bytes, offset + 1, 8), NumberStyles.HexNumber);
            using var record = JsonDocument.Parse(bytes.AsMemory(offset + RecordFrame.HeaderSize, length - RecordFrame.HeaderSize));
            records.Add(record.RootElement.Clone());
            offset += length;
        }
        return records.ToArray();
    }

    internal static IEnumerable<string?> Modules(IEnumerable<JsonElement> frames) =>
        frames.Select(record => record.GetProperty("module").GetString());

    internal static IEnumerable<long> Sequences(IEnumerable<JsonElement> frames) =>
        frames.Select(record => Convert.ToInt64(record.GetProperty("sequence").GetString(), 16));

    internal sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("diagnostics-test-");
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
    }
}
