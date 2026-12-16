using System.Text.Json;
using LinkEts2Nav.Diagnostics;
using Xunit;
using static Diagnostics.Tests.RecorderTestTools;

namespace Diagnostics.Tests;

public sealed class DiagnosticRecorderTests
{
    [Fact]
    public void WritesSynchronouslyInOrderAndCallbackDataOutlivesTheCallerDocument()
    {
        using var temp = new TestDirectory();
        var diagnostics = new MemoryStream();
        var ring = new MemoryStream();
        var recorder = new DiagnosticRecorder(diagnostics, ring, 4096);
        var callbacks = new List<(string Module, JsonElement Data)>();
        var second = new List<string>();
        var caller = Environment.CurrentManagedThreadId;
        var callbackThreads = new List<int>();
        recorder.Subscribe((module, data) =>
        {
            callbackThreads.Add(Environment.CurrentManagedThreadId);
            callbacks.Add((module, data));
        });
        recorder.Subscribe((module, _) => second.Add(module));

        using (var original = JsonDocument.Parse("""{"field":"原始字段"}"""))
        {
            Assert.True(recorder.RecordDiagnostic("A", original.RootElement));
            Assert.Equal(["A"], Modules(ReadFrames(diagnostics.ToArray())));
            Assert.Single(callbacks);
        }

        Assert.True(recorder.RecordState("B", Value));
        Assert.True(recorder.RecordDiagnostic("C", Value));
        Assert.Equal(["A", "C"], Modules(ReadFrames(diagnostics.ToArray())));
        Assert.Equal(["A", "B", "C"], Modules(ReadFrames(ring.ToArray())));
        Assert.Equal([1L, 2L, 3L], Sequences(ReadFrames(ring.ToArray())));
        Assert.Equal(["A", "C"], callbacks.Select(entry => entry.Module));
        Assert.Equal(["A", "C"], second);
        Assert.All(callbackThreads, thread => Assert.Equal(caller, thread));
        Assert.Equal("原始字段", callbacks[0].Data.GetProperty("field").GetString());
        Assert.Null(recorder.Stop());
    }

    [Fact]
    public void RestartsWithNewFilesAndBacksUpOnlyThePreviousNonemptyFiles()
    {
        using var temp = new TestDirectory();
        var diagnostics = temp.At(DiagnosticRecorder.DiagnosticFileName);
        var ring = temp.At(DiagnosticRecorder.RingFileName);
        byte[][]? previous = null;
        DiagnosticRecorder? last = null;
        var callbackCount = 0;

        for (var round = 0; round < 3; round++)
        {
            var recorder = DiagnosticRecorder.Start(temp.Path);
            Assert.Equal(0, new FileInfo(diagnostics).Length);
            Assert.Equal(0, new FileInfo(ring).Length);
            if (previous is null)
            {
                Assert.Empty(Directory.EnumerateFiles(temp.Path, "*.bak"));
                recorder.Subscribe((_, _) => callbackCount++);
            }
            else
            {
                Assert.Equal(2, Directory.EnumerateFiles(temp.Path, "*.bak").Count());
                Assert.Equal(previous[0], File.ReadAllBytes(diagnostics + ".bak"));
                Assert.Equal(previous[1], File.ReadAllBytes(ring + ".bak"));
                Assert.Throws<InvalidOperationException>(() => last!.RecordState("old", Value));
            }

            var destination = temp.At($"saved-{round}");
            Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(destination, null));
            Assert.True(recorder.RecordDiagnostic($"round-{round}", Value));
            recorder.SaveReplay(destination, null);
            Assert.Equal([$"round-{round}"], Modules(ReadSaved(destination)));
            Assert.Null(recorder.Stop());
            previous = [File.ReadAllBytes(diagnostics), File.ReadAllBytes(ring)];
            last = recorder;
        }
        Assert.Equal(1, callbackCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyOrMissingFileLeavesItsBackupAlone(bool existingBackup)
    {
        using var temp = new TestDirectory();
        var diagnostics = temp.At(DiagnosticRecorder.DiagnosticFileName);
        var ring = temp.At(DiagnosticRecorder.RingFileName);
        File.WriteAllBytes(diagnostics, []);
        File.WriteAllText(ring, "old ring");
        if (existingBackup)
            File.WriteAllText(diagnostics + ".bak", "old diagnostics");

        Assert.Null(DiagnosticRecorder.Start(temp.Path).Stop());
        Assert.Equal("old ring", File.ReadAllText(ring + ".bak"));
        Assert.Equal(existingBackup, File.Exists(diagnostics + ".bak"));
        if (existingBackup)
            Assert.Equal("old diagnostics", File.ReadAllText(diagnostics + ".bak"));

        File.Delete(diagnostics);
        File.Delete(ring);
        Assert.Null(DiagnosticRecorder.Start(temp.Path).Stop());
        Assert.Equal("old ring", File.ReadAllText(ring + ".bak"));
        Assert.Equal(existingBackup, File.Exists(diagnostics + ".bak"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InitializationFailurePreservesPreviousDataAndCanBeRetried(bool failBackup)
    {
        using var temp = new TestDirectory();
        var diagnostics = temp.At(DiagnosticRecorder.DiagnosticFileName);
        var ring = temp.At(DiagnosticRecorder.RingFileName);
        File.WriteAllText(diagnostics, "previous diagnostics");
        if (failBackup)
        {
            File.WriteAllText(ring, "previous ring");
            Directory.CreateDirectory(ring + ".bak");
        }
        else
        {
            File.WriteAllText(ring + ".bak", "previous ring");
            Directory.CreateDirectory(ring);
        }

        var error = Record.Exception(() => DiagnosticRecorder.Start(temp.Path));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal("previous diagnostics", File.ReadAllText(diagnostics + ".bak"));
        Assert.Equal("previous ring", File.ReadAllText(failBackup ? ring : ring + ".bak"));
        Directory.Delete(failBackup ? ring + ".bak" : ring);
        Assert.Null(DiagnosticRecorder.Start(temp.Path).Stop());
        Assert.Equal("previous diagnostics", File.ReadAllText(diagnostics + ".bak"));
        Assert.Equal("previous ring", File.ReadAllText(ring + ".bak"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcceptsExactCapacityAndReportsOneByteOverWithoutRecordingOversizedReplay(bool diagnostic)
    {
        using var temp = new TestDirectory();
        var log = new MemoryStream();
        var replay = new MemoryStream();
        const int capacity = 2048;
        var kind = diagnostic ? RecordKind.Diagnostic : RecordKind.State;
        var recorder = new DiagnosticRecorder(log, replay, capacity);
        var callbacks = new List<string>();
        recorder.Subscribe((module, _) => callbacks.Add(module));
        bool Submit(string module, JsonElement data) =>
            diagnostic ? recorder.RecordDiagnostic(module, data) : recorder.RecordState(module, data);

        Assert.True(Submit("fits", Payload(capacity, "fits", kind)));
        Assert.Equal(capacity, replay.Length);
        Assert.False(Submit("over", Payload(capacity + 1, "over", kind)));
        Assert.Equal(diagnostic ? ["fits", "Diagnostics"] : new[] { "Diagnostics" }, callbacks);
        var persisted = ReadFrames(log.ToArray());
        Assert.Equal(diagnostic ? ["fits", "over", "Diagnostics"] : new[] { "Diagnostics" }, Modules(persisted));
        var details = persisted[^1].GetProperty("content");
        Assert.Equal("over", details.GetProperty("module").GetString());
        Assert.Contains("2049", details.GetProperty("reason").GetString());
        Assert.Contains("2048", details.GetProperty("reason").GetString());
        recorder.SaveReplay(temp.At("saved"), null);
        Assert.Equal(["Diagnostics"], Modules(ReadSaved(temp.At("saved"))));
        Assert.Contains("1 次", recorder.Stop());
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("diagnostics")]
    [InlineData("replay")]
    [InlineData("export")]
    public void FileFailureRecordsAnExceptionOnceAndRecordingContinues(string operation)
    {
        using var temp = new TestDirectory();
        var diagnostics = new ControlledStream();
        var replay = new ControlledStream();
        const int capacity = 4096;
        var recorder = new DiagnosticRecorder(diagnostics, replay, capacity);
        var callbacks = new List<string>();
        recorder.Subscribe((module, _) => callbacks.Add(module));

        if (operation == "clear")
        {
            Assert.True(recorder.RecordState("full", Payload(capacity, "full")));
            replay.BeforeWrite = bytes =>
            {
                Assert.Equal(0, bytes[0]);
                replay.BeforeWrite = null;
                throw new IOException("Injected clear error");
            };
        }
        else if (operation == "diagnostics")
        {
            diagnostics.BeforeWrite = _ =>
            {
                diagnostics.BeforeWrite = null;
                throw new IOException("Injected diagnostic error");
            };
        }
        else if (operation == "replay")
        {
            replay.BeforeWrite = _ =>
            {
                replay.BeforeWrite = null;
                throw new IOException("Injected replay error");
            };
        }
        else
        {
            Assert.True(recorder.RecordState("existing", Value));
            replay.BeforeRead = () =>
            {
                replay.BeforeRead = null;
                throw new IOException("Injected export error");
            };
        }

        var save = temp.At("saved");
        if (operation == "export")
            Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(save, null));
        else
            Assert.False(recorder.RecordDiagnostic("origin", Value));

        Assert.False(Directory.Exists(save));
        Assert.Empty(Directory.EnumerateDirectories(temp.Path, ".replay-*"));
        Assert.Equal(["Diagnostics"], callbacks);
        var messages = ReadFrames(diagnostics.ToArray());
        Assert.Equal(operation is "clear" or "replay" ? ["origin", "Diagnostics"] : new[] { "Diagnostics" }, Modules(messages));
        recorder.SaveReplay(save, null);
        var saved = ReadSaved(save);
        Assert.Equal(operation == "export" ? ["existing", "Diagnostics"] : new[] { "Diagnostics" }, Modules(saved));
        Assert.Equal(messages[^1].GetRawText(), saved[^1].GetRawText());
        recorder.Subscribe((_, _) => throw new ApplicationException("callback failure"));
        recorder.Subscribe((module, _) => callbacks.Add(module));
        Assert.True(recorder.RecordDiagnostic("next", Value));
        Assert.Equal(["Diagnostics", "next", "next"], callbacks);
        var summary = recorder.Stop();
        Assert.Contains("失败（1 次）", summary);
        Assert.Contains("诊断回调错误（1 次）", summary);
    }

    [Theory]
    [InlineData("diagnostic", "diagnostics")]
    [InlineData("diagnostic", "replay")]
    [InlineData("state", "diagnostics")]
    [InlineData("state", "replay")]
    [InlineData("save", "diagnostics")]
    [InlineData("save", "replay")]
    [InlineData("state", "oversize")]
    [InlineData("state", "clear")]
    public void FailureToRecordTheExceptionIsFatal(string origin, string secondFailure)
    {
        using var temp = new TestDirectory();
        var diagnostics = new ControlledStream();
        var replay = new ControlledStream();
        var capacity = secondFailure == "oversize" ? 250 : 4096;
        var recorder = new DiagnosticRecorder(diagnostics, replay, capacity);
        var callbackCount = 0;
        recorder.Subscribe((_, _) => callbackCount++);
        if (origin == "save" || secondFailure == "clear")
        {
            var payload = secondFailure == "clear" ? Payload(capacity, "A") : Value;
            Assert.True(recorder.RecordState("A", payload));
        }

        if (secondFailure is "diagnostics" or "replay")
        {
            var stream = secondFailure == "diagnostics" ? diagnostics : replay;
            stream.BeforeWrite = bytes =>
            {
                if (bytes[0] == RecordFrame.Marker)
                    throw new IOException("Injected write error");
            };
        }
        if (secondFailure == "clear")
            replay.BeforeWrite = _ => throw new IOException("Injected clear error");

        if (origin == "save")
            replay.BeforeRead = () => throw new IOException("Injected read error");

        var fatal = Assert.Throws<FatalDiagnosticException>(() =>
        {
            switch (origin)
            {
                case "diagnostic": recorder.RecordDiagnostic("A", Value); break;
                case "state": recorder.RecordState("A", Payload(capacity + 1, "A")); break;
                case "save": recorder.SaveReplay(temp.At("save"), null); break;
            }
        });

        Assert.Equal(2, Assert.IsType<AggregateException>(fatal.InnerException).InnerExceptions.Count);
        Assert.Equal(0, callbackCount);
        diagnostics.BeforeWrite = null;
        replay.BeforeWrite = null;
        replay.BeforeRead = null;
        Assert.NotNull(recorder.Stop());
    }
}
