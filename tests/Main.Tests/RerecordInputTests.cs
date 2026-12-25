using System.Buffers.Binary;
using System.Runtime.Versioning;
using LinkEts2Nav;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using Replay.Tests;
using Row = (long Frame, LinkEts2Nav.Replay.RecordKind Kind,
    System.Collections.Generic.IReadOnlyDictionary<string, System.ReadOnlyMemory<byte>> Entries);

namespace Main.Tests;

[SupportedOSPlatform("windows")]
public sealed class RerecordInputTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("eof")]
    [InlineData("bad end")]
    [InlineData("cancel")]
    [InlineData("bad input")]
    public void AStagedFrameOnlyRunsAfterAValidEnd(string fault)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var state = new ObservedInput();
        var rejection = new FormatException("Test decoder rejected the frame.");
        var executed = new List<long>();
        long final = -1;
        var injected = new List<long>();
        var endOffered = new Dictionary<int, long>();
        var enteredFrame = new Dictionary<long, long>();
        var output = Directory.CreateTempSubdirectory("rerecord-frames-");
        var advancedAfterInput = new List<long>();
        NavigationSession? session = null;

        IEnumerable<Row> Read()
        {
            yield return Keyframe(0);
            for (var i = 1; i <= 51; i++)
            {
                if (i is 1 or 51)
                {
                    var before = session!.CurrentFrame();
                    yield return (i, RecordKind.Input, Entries(("GameInput", new byte[] { (byte)i })));
                    Assert.Equal(before, session.CurrentFrame());
                    Assert.True(state.Pending);
                    advancedAfterInput.Add(before);
                    yield return (i, RecordKind.Input, Entries(("GameDataManager", new byte[] { 7 })));
                    Assert.Equal(before, session.CurrentFrame());
                    Assert.True(state.Pending);
                }
                if (i == 51 && fault != "valid")
                {
                    if (fault == "cancel") exit.Cancel();
                    if (fault != "bad end") yield break;
                    yield return (i, RecordKind.FrameEnd, Entries(("Driver", new byte[] { 1 })));
                    yield break;
                }
                endOffered[i] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                yield return End(i);
                Assert.Equal(i, session!.CurrentFrame());
                Assert.Equal(i, executed.Last());
                if (i == 50) yield return Keyframe(50);
            }
        }

        void ObserveInput(ReadOnlyMemory<byte> data)
        {
            injected.Add(session!.CurrentFrame());
            if (fault == "bad input" && data.Span[0] == 51) throw rejection;
        }

        var error = Record.Exception(() => NavigationSession.Run(exit.Token, owner =>
        {
            session = owner;
            var source = new RerecordInput(Read().GetEnumerator(), owner.IsStopping);
            owner.OnStop(source.Dispose);
            Assert.True(source.ReadInitialKeyframe());
            owner.OnStop(() => final = owner.CurrentFrame());
            owner.ConfigureRecording(owner.StartRecorder(output.FullName, new ReplayTestDiagnostics()));
            state.OnInput = ObserveInput;
            owner.StartMainLoop(() =>
            {
                executed.Add(owner.CurrentFrame());
                enteredFrame[owner.CurrentFrame()] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert.Equal(owner.CurrentFrame() is 1 or 51, state.Pending);
                state.Pending = false;
                return false;
            }, (() => source.PrepareFrame(owner.CurrentFrame() + 1, state), _ => exit.Cancel()));
        }));

        Replay.Tests.ReplayFile[] rows;
        try { rows = Replay.Tests.ReplayFile.Read(output.GetFiles("*.lnr").Single().FullName); }
        finally { output.Delete(recursive: true); }

        Assert.Equal([0L, 50L], injected);
        Assert.Equal(fault == "bad input" ? [0L] : new long[] { 0, 50 }, advancedAfterInput);
        var lastFrame = fault == "valid" ? 51 : 50;
        Assert.Equal(Enumerable.Range(1, lastFrame).Select(number => (long)number), executed);
        Assert.Equal(lastFrame, final);
        Assert.Equal(executed, rows.Where(row => row.Kind == (byte)RecordKind.FrameEnd).Select(row => row.Frame));
        foreach (var frame in lastFrame == 51 ? new[] { 1, 51 } : [1])
        {
            var end = Assert.Single(rows, row => row.Frame == frame && row.Kind == (byte)RecordKind.FrameEnd);
            var startedAt = BinaryPrimitives.ReadInt64LittleEndian(Assert.Single(end.Entries).Data);
            Assert.InRange(startedAt, endOffered[frame], enteredFrame[frame]);
        }
        if (fault is "cancel" or "valid") Assert.Null(error);
        else if (fault == "bad input")
        {
            Assert.Same(rejection, error);
            Assert.Contains(nameof(ObserveInput), rejection.StackTrace);
            Assert.Equal(51L, rejection.Data[NavigationSession.ErrorFrameKey]);
        }
        else Assert.Contains("第 51 帧", Assert.IsType<InvalidDataException>(error).Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void FirstInputReportsItsFrameAndExpectedCheckpoint(long frame)
    {
        var input = (frame, RecordKind.Input, (IReadOnlyDictionary<string, ReadOnlyMemory<byte>>)
            Entries(("GameInput", new byte[] { 7 })));
        using var source = new RerecordInput(new[] { input }.AsEnumerable().GetEnumerator(), () => false);
        var error = Assert.Throws<InvalidDataException>(() => source.ReadInitialKeyframe());
        Assert.Contains($"第 {frame} 帧", error.Message);
        Assert.Contains("应为第 0 帧全局关键帧", error.Message);
    }

    [Theory]
    [InlineData("jump")]
    [InlineData("repeated end")]
    [InlineData("input jump")]
    public void InputAndEndMustBelongToTheNextFrame(string fault)
    {
        var extra = fault switch
        {
            "jump" => End(3),
            "repeated end" => End(1),
            _ => (3L, RecordKind.Input, Entries(("GameInput", Array.Empty<byte>())))
        };
        using var source = new RerecordInput(new[] { Keyframe(0), End(1), extra }.AsEnumerable().GetEnumerator(), () => false);
        var input = new ObservedInput();
        Assert.True(source.ReadInitialKeyframe());
        Assert.True(source.PrepareFrame(1, input));
        var error = Assert.Throws<InvalidDataException>(() => source.PrepareFrame(2, input));
        Assert.Contains($"第 {extra.Item1} 帧", error.Message);
        Assert.Contains("应为第 2 帧", error.Message);
        Assert.False(input.Pending);
    }

    internal static Row Keyframe(long frame) => (frame, RecordKind.Keyframe,
        Entries(("Driver", Number(frame)), ("GameInput", new byte[] { 255 })));

    internal static Row End(long frame, long time = -3000) => (frame, RecordKind.FrameEnd, Entries(("Driver", Number(time))));

    internal static Dictionary<string, ReadOnlyMemory<byte>> Entries(params (string Module, byte[] Data)[] entries) =>
        entries.ToDictionary(entry => entry.Module, entry => (ReadOnlyMemory<byte>)entry.Data);

    internal static byte[] Number(long value)
    {
        var bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }

    internal static Guid Write(string file, IEnumerable<Row> rows)
    {
        var session = Guid.NewGuid();
        using var writer = new BinaryWriter(File.Create(file));
        long sequence = 0;
        foreach (var row in rows)
        {
            writer.Write("LNR1"u8);
            var length = 49 + row.Entries.Sum(entry => 8 + System.Text.Encoding.UTF8.GetByteCount(entry.Key) + entry.Value.Length);
            writer.Write(length);
            writer.Write(session.ToByteArray());
            writer.Write(++sequence);
            writer.Write(row.Frame);
            writer.Write((byte)row.Kind);
            writer.Write(row.Entries.Count);
            foreach (var (name, value) in row.Entries)
            {
                var key = System.Text.Encoding.UTF8.GetBytes(name);
                writer.Write(key.Length);
                writer.Write(value.Length);
                writer.Write(key);
                writer.Write(value.Span);
            }
            writer.Write(length);
        }
        return session;
    }

    private sealed class ObservedInput : IReplayInput
    {
        internal bool Pending { get; set; }
        internal Action<ReadOnlyMemory<byte>>? OnInput { get; set; }

        public void AcceptReplayInput(ReadOnlyMemory<byte> data)
        {
            Assert.False(Pending);
            OnInput?.Invoke(data);
            Pending = true;
        }
    }
}
