using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using TruckLib;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace GameDataManager.Tests;

public sealed class SectorSessionTests
{
    [Fact]
    public void LiveRequestsWaitForFirstSourceAndAreDeduplicatedAcrossPublication()
    {
        using var fixture = new MapFixture();
        var archive = fixture.CreateMap("live");
        using var harness = new Session();
        var gdm = harness.Start();
        ISectorLoadRequester requests = gdm;
        ISectorLoadCallbackRegistry callbacks = gdm;
        var calls = 0;
        callbacks.RegisterSectorLoaded(0, 0, () => calls++);
        Parallel.For(0, 64, _ => requests.RequestSector(0, 0));
        gdm.SynchronizeFrame();
        gdm.SynchronizeFrame();
        Assert.Equal(2, harness.SourceQueries);
        Assert.Equal(0, calls);
        Assert.Empty(harness.Records);

        harness.Map = fixture.Source(archive);
        gdm.SynchronizeFrame();
        Assert.Equal(0, calls);
        Assert.Empty(harness.Records);
        harness.Map = fixture.Source(Path.Combine(fixture.Directory.FullName, "unavailable.scs"));

        DriveUntil(gdm, () => calls == 1 || !harness.Errors.IsEmpty);
        Assert.Empty(harness.Errors);
        Assert.Equal(1, calls);
        Assert.Equal(3, harness.SourceQueries);
        requests.RequestSector(0, 0);
        Assert.Null(callbacks.RegisterSectorLoaded(0, 0, () => calls++));
        DriveUntil(gdm, () => calls == 2);
        Assert.Single(harness.Records);
        Assert.Equal(Encode((0, 0)), harness.Records[0]);
        Assert.Equal(Encode((0, 0)), gdm.CaptureKeyframe().ToArray());
    }

    [Fact]
    public async Task AReadInProgressAllowsRequestsAndBothModesOpenEachSectorFileOnce()
    {
        using var fixture = new MapFixture();
        var map = fixture.Source(fixture.CreateMap("reads"));
        using var live = new Session { Map = map };
        using var playback = new Session { Map = map };
        using var resumeFirst = new ManualResetEventSlim();
        using var resumeSecond = new ManualResetEventSlim();
        var readingFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readingSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string firstBase = "/map/test/sec+0000+0000.base";
        const string secondBase = "/map/extra/sec+0001+0000.base";
        var liveOpens = new ConcurrentDictionary<string, int>();
        var replayOpens = new ConcurrentDictionary<string, int>();
        var gdm = live.Start(files => new ObservedFiles(files, path =>
        {
            liveOpens.AddOrUpdate(path, 1, (_, count) => count + 1);
            if (path == firstBase)
            {
                readingFirst.TrySetResult();
                Assert.True(resumeFirst.Wait(TimeSpan.FromSeconds(10)));
            }
            if (path == secondBase)
            {
                readingSecond.TrySetResult();
                Assert.True(resumeSecond.Wait(TimeSpan.FromSeconds(10)));
            }
        }));
        var replay = playback.StartReplay(files => new ObservedFiles(files,
            path => replayOpens.AddOrUpdate(path, 1, (_, count) => count + 1)));

        try
        {
            ISectorLoadRequester requests = gdm;
            gdm.SynchronizeFrame();
            replay.SynchronizeFrame();
            Assert.Empty(liveOpens);
            Assert.Empty(replayOpens);
            requests.RequestSector(0, 0);
            await readingFirst.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await Task.Run(() =>
            {
                requests.RequestSector(0, 0);
                requests.RequestSector(1, 0);
            }, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Empty(live.Records);

            resumeFirst.Set();
            await readingSecond.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            gdm.SynchronizeFrame();
            Assert.Equal(Encode((0, 0)), Assert.Single(live.Records));
            requests.RequestSector(0, 0);
            requests.RequestSector(1, 0);

            replay.AcceptReplayInput(live.Records[0]);
            Assert.Empty(playback.Records);
            Assert.Equal(Encode(), replay.CaptureKeyframe().ToArray());
            replay.SynchronizeFrame();

            resumeSecond.Set();
            DriveUntil(gdm, () => live.Records.Count == 2 || !live.Errors.IsEmpty);
            Assert.Empty(live.Errors);
            Assert.Equal(Encode((1, 0)), live.Records[1]);
            live.Stop();

            replay.AcceptReplayInput(live.Records[1]);
            replay.SynchronizeFrame();
            Assert.Equal(live.Records.Count, playback.Records.Count);
            for (var i = 0; i < live.Records.Count; i++)
                Assert.Equal(live.Records[i], playback.Records[i]);

            Assert.Equal(liveOpens.OrderBy(entry => entry.Key), replayOpens.OrderBy(entry => entry.Key));
            foreach (var path in new[] { firstBase, secondBase })
            foreach (var extension in new[] { ".desc", ".base", ".data", ".aux", ".snd", ".layer" })
                Assert.Equal(1, liveOpens[Path.ChangeExtension(path, extension)]);
        }
        finally
        {
            resumeFirst.Set();
            resumeSecond.Set();
        }
    }

    [Fact]
    public async Task PublicationIncludesTheWholeBatchAndAllowsImmediateCallbacksDuringNotification()
    {
        using var fixture = new MapFixture();
        using var harness = new Session { Map = fixture.Source(fixture.CreateMap("batch")) };
        var gdm = harness.StartReplay();
        ISectorLoadCallbackRegistry callbacks = gdm;
        var order = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();

        gdm.RestoreReplayKeyframe(Encode());
        callbacks.RegisterSectorLoaded(0, 0, () =>
        {
            order.Enqueue("first");
            Assert.Null(callbacks.RegisterSectorLoaded(1, 0, () => order.Enqueue("nested")));
            entered.SetResult();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(10)));
        });
        var cancelAfterPublication = callbacks.RegisterSectorLoaded(1, 0, () => order.Enqueue("cancelled"));
        callbacks.RegisterSectorLoaded(1, 0, () => order.Enqueue("second"));
        gdm.AcceptReplayInput(Encode((0, 0), (1, 0)));

        Assert.Empty(order);
        Assert.Equal(Encode(), gdm.CaptureKeyframe().ToArray());
        var frame = Task.Run(gdm.SynchronizeFrame, TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(Encode((0, 0), (1, 0)), gdm.CaptureKeyframe().ToArray());
            int callingThread = Environment.CurrentManagedThreadId;
            Assert.Null(callbacks.RegisterSectorLoaded(1, 0, () =>
            {
                Assert.Equal(callingThread, Environment.CurrentManagedThreadId);
                order.Enqueue("immediate");
            }));
            cancelAfterPublication!.Dispose();
            callbacks.RegisterSectorLoaded(2, 0, () => order.Enqueue("later"));
        }
        finally { resume.Set(); }
        await frame;
        Assert.Equal(["first", "nested", "immediate", "second"], order.ToArray());

        gdm.AcceptReplayInput(Encode((2, 0)));
        gdm.SynchronizeFrame();
        gdm.SynchronizeFrame();
        Assert.Equal(["first", "nested", "immediate", "second", "later"], order.ToArray());
        Assert.Equal(2, harness.Records.Count);
    }

    [Fact]
    public void ReplayChecksAndCorrectsKeyframesWithoutRebuildingOrRunningOldCallbacks()
    {
        using var fixture = new MapFixture();
        using var harness = new Session { Map = fixture.Source(fixture.CreateMap("keyframe")) };
        var gdm = harness.StartReplay();
        ISectorLoadCallbackRegistry callbacks = gdm;
        var called = 0;
        var first = Encode((0, 0));
        var both = Encode((0, 0), (1, 0));

        gdm.RestoreReplayKeyframe(first);
        var cancelled = callbacks.RegisterSectorLoaded(1, 0, () => called += 100);
        callbacks.RegisterSectorLoaded(1, 0, () => called += 1);
        Assert.Equal(KeyframeCheckResult.Matched, gdm.CheckReplayKeyframe(first));
        Assert.Equal(KeyframeCheckResult.CanRestoreLocally, gdm.CheckReplayKeyframe(both));
        Assert.Equal(KeyframeCheckResult.RequiresGlobalRestore, gdm.CheckReplayKeyframe(Encode((2, 0))));
        Assert.Throws<InvalidOperationException>(() => gdm.CorrectReplayKeyframe(Encode((2, 0))));
        Assert.Equal(first, gdm.CaptureKeyframe().ToArray());
        Assert.Equal(0, called);
        Assert.Equal(2, harness.Warnings.Count);
        Assert.All(harness.Warnings, warning => Assert.Equal(2, warning.Length));
        Assert.Equal(1, harness.SourceQueries);

        gdm.CorrectReplayKeyframe(both);
        Assert.Equal(both, gdm.CaptureKeyframe().ToArray());
        Assert.Equal(KeyframeCheckResult.Matched, gdm.CheckReplayKeyframe(Encode((1, 0), (0, 0))));
        Assert.Equal(KeyframeCheckResult.RequiresGlobalRestore, gdm.CheckReplayKeyframe(first));
        Assert.Equal(KeyframeCheckResult.RequiresGlobalRestore, gdm.CheckReplayKeyframe(Encode()));
        Assert.Equal(0, called);
        Assert.Null(callbacks.RegisterSectorLoaded(1, 0, () => called += 10));
        cancelled!.Dispose();
        gdm.SynchronizeFrame();
        gdm.SynchronizeFrame();
        Assert.Equal(11, called);
        Assert.Empty(harness.Records);
        Assert.Equal(1, harness.SourceQueries);
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("correct")]
    [InlineData("input")]
    public void FailedSecondSectorNeverPublishesTheFirst(string operation)
    {
        using var fixture = new MapFixture();
        using var harness = new Session { Map = fixture.Source(fixture.CreateMap("broken", corruptSecond: true)) };
        var gdm = harness.StartReplay();
        var calls = 0;
        if (operation != "restore")
        {
            gdm.RestoreReplayKeyframe(Encode());
            ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(0, 0, () => calls++);
        }
        var both = Encode((0, 0), (1, 0));
        var error = Assert.Throws<InvalidDataException>(() =>
        {
            switch (operation)
            {
                case "restore": gdm.RestoreReplayKeyframe(both); break;
                case "correct": gdm.CorrectReplayKeyframe(both); break;
                case "input": gdm.AcceptReplayInput(both); break;
            }
        });
        Assert.Contains("/map/extra/sec+0001+0000.base", error.Message);
        Assert.IsType<EndOfStreamException>(error.InnerException);
        gdm.SynchronizeFrame();
        Assert.Equal(Encode(), gdm.CaptureKeyframe().ToArray());
        Assert.Equal(0, calls);
        Assert.Empty(harness.Records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CorruptPrefabFailsInBothModes(bool replay)
    {
        using var fixture = new MapFixture();
        using var harness = new Session { Map = fixture.Source(fixture.CreateMap("broken", corruptPrefab: true)) };
        var gdm = replay ? harness.StartReplay() : harness.Start();
        int called = 0;
        ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(0, 0, () => called++);
        gdm.SynchronizeFrame();
        InvalidDataException error;
        if (replay)
            error = Assert.Throws<InvalidDataException>(() => gdm.AcceptReplayInput(Encode((0, 0))));
        else
        {
            ((ISectorLoadRequester)gdm).RequestSector(0, 0);
            DriveUntil(gdm, () => !harness.Errors.IsEmpty);
            error = Assert.IsType<InvalidDataException>(Assert.Single(harness.Errors));
        }
        Assert.Contains("/map/test/sec+0000+0000.base", error.Message);
        Assert.Contains(MapFixture.PpdPath, error.InnerException!.Message);
        Assert.NotNull(error.InnerException.InnerException);
        Assert.Equal(0, called);
        Assert.Equal(Encode(), gdm.CaptureKeyframe().ToArray());
    }

    [Fact]
    public void ReplayUsesOnlyPublishedSourcesAndDiscardsInputsOnStop()
    {
        using var fixture = new MapFixture();
        using var harness = new Session();
        var gdm = harness.StartReplay();
        gdm.RestoreReplayKeyframe(Encode());
        Assert.Equal(1, harness.SourceQueries);
        Assert.Throws<InvalidOperationException>(() => gdm.AcceptReplayInput(Encode((0, 0))));
        Assert.Equal(1, harness.SourceQueries);
        harness.Map = fixture.Source(fixture.CreateMap("source"));
        gdm.SynchronizeFrame();
        var count = 0;
        ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(0, 0, () => count++);
        ((ISectorLoadRequester)gdm).RequestSector(0, 0);
        ((ISectorLoadRequester)gdm).RequestSector(0, 0);
        Assert.Equal(Encode(), gdm.CaptureKeyframe().ToArray());
        gdm.AcceptReplayInput(Encode((0, 0)));
        harness.Stop();
        gdm.SynchronizeFrame();
        Assert.Equal(0, count);
        Assert.Empty(harness.Records);
        Assert.Empty(harness.Errors);
    }

    [Fact]
    public void LiveReplayEntryPointsFailBeforeQueryAndStopWhileWaitingForSource()
    {
        using var harness = new Session();
        var gdm = harness.Start();
        ((ISectorLoadRequester)gdm).RequestSector(0, 0);
        Assert.Throws<InvalidOperationException>(() => gdm.RestoreReplayKeyframe(Encode()));
        Assert.Throws<InvalidOperationException>(() => gdm.CorrectReplayKeyframe(Encode((0, 0))));
        Assert.Throws<InvalidOperationException>(() => gdm.AcceptReplayInput(Encode((0, 0))));
        Assert.Equal(0, harness.SourceQueries);
        harness.Stop();
        Assert.Empty(harness.Errors);
    }

    [Fact]
    public void RestoreRejectsMalformedKeyframesAndMissingMapSource()
    {
        using var harness = new Session();
        var gdm = harness.StartReplay();
        Assert.Throws<InvalidDataException>(() => gdm.RestoreReplayKeyframe(new byte[] { 1, 2, 3 }));
        Assert.Throws<InvalidDataException>(() => gdm.RestoreReplayKeyframe(Encode((1, 0), (1, 0))));
        Assert.Equal(0, harness.SourceQueries);
        Assert.Contains("(1, 0)", Assert.Throws<InvalidOperationException>(() =>
            gdm.RestoreReplayKeyframe(Encode((1, 0)))).Message);
        Assert.Equal(Encode(), gdm.CaptureKeyframe().ToArray());
    }

    private static void DriveUntil(LinkEts2Nav.Map.GameDataManager gdm, Func<bool> complete)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            gdm.SynchronizeFrame();
            return complete();
        }, TimeSpan.FromSeconds(10)));
    }

    private static byte[] Encode(params (int X, int Z)[] coordinates)
    {
        var data = new byte[4 + coordinates.Length * 8];
        BinaryPrimitives.WriteInt32LittleEndian(data, coordinates.Length);
        for (var i = 0; i < coordinates.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4 + i * 8), coordinates[i].X);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + i * 8), coordinates[i].Z);
        }
        return data;
    }

    private sealed class ObservedFiles(IFileSystem source, Action<string> opened) : IFileSystem
    {
        public char DirectorySeparator => source.DirectorySeparator;
        public IList<string> GetFiles(string path) => source.GetFiles(path);
        public bool FileExists(string path) => source.FileExists(path);
        public Stream Open(string path)
        {
            opened(path);
            return source.Open(path);
        }
        public string GetParent(string path) => source.GetParent(path);
        public bool DirectoryExists(string path) => source.DirectoryExists(path);
        public byte[] ReadAllBytes(string path) => source.ReadAllBytes(path);
        public string ReadAllText(string path) => source.ReadAllText(path);
        public string ReadAllText(string path, Encoding encoding) => source.ReadAllText(path, encoding);
    }

    private sealed class Session : IModuleLoggerRegistry, IModuleLogger, IOfficialMapSourceProvider, IReplayAppender, IDisposable
    {
        private readonly Stack<Action> cleanup = new();
        private readonly CancellationTokenSource stopping = new();
        internal readonly ConcurrentQueue<Exception> Errors = new();
        internal readonly List<byte[]> Records = [];
        internal readonly List<object?[]> Warnings = [];
        internal MapSource? Map { get; set; }
        internal int SourceQueries { get; private set; }

        internal LinkEts2Nav.Map.GameDataManager Start() =>
            LinkEts2Nav.Map.GameDataManager.Start(stopping.Token, Errors.Enqueue, cleanup.Push, this, this, this);

        internal LinkEts2Nav.Map.GameDataManager Start(Func<IFileSystem, IFileSystem> observe) =>
            new(this, Register("GameDataManager"), this,
                submit => new ThreadedSectorReadDriver(stopping.Token, Errors.Enqueue, submit, cleanup.Push, observe),
                cleanup.Push);

        internal LinkEts2Nav.Map.GameDataManager StartReplay(Func<IFileSystem, IFileSystem> observe) =>
            new(this, Register("GameDataManager"), this, _ => new ReplaySectorReadDriver(cleanup.Push, observe), cleanup.Push);

        internal LinkEts2Nav.Map.GameDataManager StartReplay() =>
            LinkEts2Nav.Map.GameDataManager.StartReplay(cleanup.Push, this, this, this);

        public MapSource? GetOfficialMapSource()
        {
            SourceQueries++;
            return Map;
        }

        public IModuleLogger Register(string module)
        {
            Assert.Equal("GameDataManager", module);
            return this;
        }

        public void Write(DiagnosticLevel level, string messageTemplate, params object?[] values)
        {
            Assert.Equal(DiagnosticLevel.Warning, level);
            Warnings.Add(values);
        }

        public void AppendData(string module, ReadOnlySpan<byte> data)
        {
            Assert.Equal("GameDataManager", module);
            Records.Add(data.ToArray());
        }

        internal void Stop()
        {
            stopping.Cancel();
            while (cleanup.TryPop(out var stop)) stop();
        }

        public void Dispose()
        {
            Stop();
            stopping.Dispose();
        }
    }
}
