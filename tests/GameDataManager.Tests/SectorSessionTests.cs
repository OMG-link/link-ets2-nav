using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using TruckLib;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Infrastructure;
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
        Assert.Equal(Checkpoint(fixture.Source(archive), (0, 0)), ((IReplayState)gdm).CaptureKeyframe().ToArray());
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
        var gdm = live.Start();
        var replay = playback.StartReplay(path => replayOpens.AddOrUpdate(path, 1, (_, count) => count + 1));
        ISectorLoadRequester requests = gdm;
        gdm.SynchronizeFrame();
        replay.SynchronizeFrame();
        var driver = Assert.IsType<ThreadedSectorReadDriver>(Reader(gdm));
        ObserveFiles(Map(driver), path =>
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
        });

        try
        {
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

            var published = 0;
            ((ISectorLoadCallbackRegistry)replay).RegisterSectorLoaded(0, 0, () => published++);
            ((IReplayInput)replay).AcceptReplayInput(live.Records[0]);
            Assert.Equal(1, replayOpens[firstBase]);
            var opensBeforeFrame = replayOpens.Values.Sum();
            // The duplicate is already in the pending batch, but the sector is not yet public.
            Assert.Throws<InvalidDataException>(() => ((IReplayInput)replay).AcceptReplayInput(live.Records[0]));
            Assert.Equal(0, published);
            Assert.Empty(playback.Records);
            Assert.Equal(Checkpoint(map), ((IReplayState)replay).CaptureKeyframe().ToArray());
            replay.SynchronizeFrame();
            Assert.Equal(opensBeforeFrame, replayOpens.Values.Sum());
            Assert.Equal(1, published);
            Assert.Equal(Checkpoint(map, (0, 0)), ((IReplayState)replay).CaptureKeyframe().ToArray());

            resumeSecond.Set();
            DriveUntil(gdm, () => live.Records.Count == 2 || !live.Errors.IsEmpty);
            Assert.Empty(live.Errors);
            Assert.Equal(Encode((1, 0)), live.Records[1]);
            live.Stop();

            ((IReplayInput)replay).AcceptReplayInput(live.Records[1]);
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
    public void MapOperationsAndCallbacksAllowConcurrentQueueAccess()
    {
        using var fixture = new MapFixture();
        var map = fixture.Source(fixture.CreateMap("queue"));
        using var harness = new Session { Map = map };
        var checkpoints = new List<string>();
        var playback = Start();
        playback.SynchronizeFrame();
        ((ISectorLoadCallbackRegistry)playback).RegisterSectorLoaded(0, 0, () => CheckQueue(playback, "callback"));
        ((IReplayInput)playback).AcceptReplayInput(Encode((0, 0)));
        Assert.Equal(["query", "deliver", "read"], checkpoints);
        playback.SynchronizeFrame();
        Assert.Equal(["query", "deliver", "read", "callback"], checkpoints);

        checkpoints.Clear();
        ((IReplayState)Start()).RestoreReplayKeyframe(Checkpoint(map, (0, 0)));
        Assert.Equal(["deliver", "read"], checkpoints);

        LinkEts2Nav.Map.GameDataManager Start()
        {
            LinkEts2Nav.Map.GameDataManager gdm = null!;
            gdm = harness.StartReplay(path =>
            {
                if (path.EndsWith(".base", StringComparison.Ordinal)) CheckQueue(gdm, "read");
            }, step => CheckQueue(gdm, step));
            return gdm;
        }

        void CheckQueue(ISectorLoadCallbackRegistry callbacks, string step)
        {
            // A same-thread registration would also succeed inside a reentrant lock.
            var registration = Task.Run(() => callbacks.RegisterSectorLoaded(9, 9, () => { })?.Dispose(),
                TestContext.Current.CancellationToken);
            Assert.True(registration.Wait(TimeSpan.FromSeconds(5)), $"Queue blocked during {step}.");
            checkpoints.Add(step);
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

        ((IReplayState)gdm).RestoreReplayKeyframe(Checkpoint(harness.Map));
        callbacks.RegisterSectorLoaded(0, 0, () =>
        {
            order.Enqueue("first");
            Assert.Null(callbacks.RegisterSectorLoaded(1, 0, () => order.Enqueue("nested")));
            entered.SetResult();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(10)));
        });
        var cancelAfterPublication = callbacks.RegisterSectorLoaded(1, 0, () => order.Enqueue("cancelled"));
        callbacks.RegisterSectorLoaded(1, 0, () => order.Enqueue("second"));
        ((IReplayInput)gdm).AcceptReplayInput(Encode((0, 0), (1, 0)));

        Assert.Empty(order);
        Assert.Equal(Checkpoint(harness.Map), ((IReplayState)gdm).CaptureKeyframe().ToArray());
        var frame = Task.Run(gdm.SynchronizeFrame, TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(Checkpoint(harness.Map, (0, 0), (1, 0)), ((IReplayState)gdm).CaptureKeyframe().ToArray());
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

        ((IReplayInput)gdm).AcceptReplayInput(Encode((2, 0)));
        gdm.SynchronizeFrame();
        gdm.SynchronizeFrame();
        Assert.Equal(["first", "nested", "immediate", "second", "later"], order.ToArray());
        Assert.Equal(2, harness.Records.Count);
    }

    [Fact]
    public void ReplayChecksCoordinatesAndSourceWithoutChangingStateOrReading()
    {
        using var fixture = new MapFixture();
        var archive = fixture.CreateMap("keyframe");
        var source = fixture.Source(archive, "extra.scs");
        using var harness = new Session { Map = fixture.Source("unused.scs") };
        var reads = 0;
        var gdm = harness.StartReplay(_ => reads++);
        var current = Checkpoint(fixture.Source(archive), (0, 0), (1, 0));
        ((IReplayState)gdm).RestoreReplayKeyframe(current);
        var beforeChecks = reads;
        Assert.True(beforeChecks > 0);
        var calls = 0;
        ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(2, 0, () => calls++);

        Assert.True(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(fixture.Source(archive), (1, 0), (0, 0))));
        Assert.False(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(fixture.Source(archive), (1, 0))));
        Assert.False(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(fixture.Source(archive), (0, 0), (1, 0), (2, 0))));
        Assert.False(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(source, (0, 0), (1, 0))));
        Assert.Equal(3, harness.Warnings.Count);
        Assert.Equal(0, harness.SourceQueries);
        Assert.Equal(beforeChecks, reads);
        Assert.Equal(0, calls);
        Assert.Equal(current, ((IReplayState)gdm).CaptureKeyframe().ToArray());
        Assert.Empty(harness.Records);
    }

    [Fact]
    public void ReplayComparesOrderedSourcePathsEvenWhenNoSectorsHaveLoaded()
    {
        using var harness = new Session();
        var source = ("/map/first.mbd", new[] { "/map/extra", "/map/extra2" }, new[] { "base.scs", "dlc.scs" });
        var gdm = harness.StartReplay();
        var key = Checkpoint(source);
        ((IReplayState)gdm).RestoreReplayKeyframe(key);
        Assert.True(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(("/map/first.mbd", new[] { "/map/extra", "/map/extra2" },
            new[] { "base.scs", "dlc.scs" }))));
        Assert.False(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(("/map/first.mbd", source.Item2,
            source.Item3.Reverse().ToArray()))));
        Assert.False(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(("/map/first.mbd", source.Item2.Reverse().ToArray(),
            source.Item3))));
        Assert.False(((IReplayState)gdm).CheckReplayKeyframe(Checkpoint(null)));
        Assert.Equal(key, ((IReplayState)gdm).CaptureKeyframe().ToArray());
        Assert.Equal(0, harness.SourceQueries);
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("input")]
    public void FailedSecondSectorNeverPublishesTheFirst(string operation)
    {
        using var fixture = new MapFixture();
        using var harness = new Session { Map = fixture.Source(fixture.CreateMap("broken", corruptSecond: true)) };
        var gdm = harness.StartReplay();
        var calls = 0;
        if (operation != "restore")
        {
            ((IReplayState)gdm).RestoreReplayKeyframe(Checkpoint(harness.Map));
            ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(0, 0, () => calls++);
        }
        var both = Encode((0, 0), (1, 0));
        var error = Assert.Throws<InvalidDataException>(() =>
        {
            switch (operation)
            {
                case "restore": ((IReplayState)gdm).RestoreReplayKeyframe(Checkpoint(harness.Map, (0, 0), (1, 0))); break;
                case "input": ((IReplayInput)gdm).AcceptReplayInput(both); break;
            }
        });
        Assert.Contains("/map/extra/sec+0001+0000.base", error.Message);
        Assert.IsType<EndOfStreamException>(error.InnerException);
        if (operation == "input") gdm.SynchronizeFrame();
        Assert.Equal(Checkpoint(operation == "restore" ? null : harness.Map), ((IReplayState)gdm).CaptureKeyframe().ToArray());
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
            error = Assert.Throws<InvalidDataException>(() => ((IReplayInput)gdm).AcceptReplayInput(Encode((0, 0))));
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
        Assert.Equal(Checkpoint(harness.Map), ((IReplayState)gdm).CaptureKeyframe().ToArray());
    }

    [Fact]
    public void ReplayUsesOnlyPublishedSourcesAndDiscardsInputsOnStop()
    {
        using var fixture = new MapFixture();
        using var harness = new Session();
        var gdm = harness.StartReplay();
        ((IReplayState)gdm).RestoreReplayKeyframe(Checkpoint(null));
        Assert.Equal(0, harness.SourceQueries);
        Assert.Throws<InvalidOperationException>(() => ((IReplayInput)gdm).AcceptReplayInput(Encode((0, 0))));
        Assert.Equal(0, harness.SourceQueries);
        harness.Map = fixture.Source(fixture.CreateMap("source"));
        gdm.SynchronizeFrame();
        var count = 0;
        ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(0, 0, () => count++);
        ((ISectorLoadRequester)gdm).RequestSector(0, 0);
        ((ISectorLoadRequester)gdm).RequestSector(0, 0);
        Assert.Equal(Checkpoint(harness.Map), ((IReplayState)gdm).CaptureKeyframe().ToArray());
        ((IReplayInput)gdm).AcceptReplayInput(Encode((0, 0)));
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
        Assert.Throws<InvalidOperationException>(() => ((IReplayState)gdm).RestoreReplayKeyframe(Encode()));
        Assert.Throws<InvalidOperationException>(() => ((IReplayInput)gdm).AcceptReplayInput(Encode((0, 0))));
        Assert.Equal(0, harness.SourceQueries);
        harness.Stop();
        Assert.Empty(harness.Errors);
    }

    [Fact]
    public void RestoreRejectsMalformedKeyframesAndMissingMapSource()
    {
        using var harness = new Session();
        var gdm = harness.StartReplay();
        Assert.Throws<InvalidDataException>(() => ((IReplayState)gdm).RestoreReplayKeyframe(new byte[] { 2 }));
        Assert.Throws<InvalidDataException>(() => ((IReplayState)gdm).RestoreReplayKeyframe(Checkpoint(null, (1, 0))));
        Assert.Throws<InvalidDataException>(() => ((IReplayState)gdm).RestoreReplayKeyframe(
            Checkpoint(("/map/test.mbd", [], []), (1, 0), (1, 0))));
        Assert.Equal(0, harness.SourceQueries);
        Assert.Equal(Checkpoint(null), ((IReplayState)gdm).CaptureKeyframe().ToArray());
    }

    private static byte[] Checkpoint(MapSource? source, params (int X, int Z)[] coordinates) =>
        SectorKeyframe.Encode(source, Encode(coordinates));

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

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "reader")]
    private static extern ref ISectorReadDriver Reader(LinkEts2Nav.Map.GameDataManager gdm);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    private static extern ref MapReader? Map(ThreadedSectorReadDriver driver);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    private static extern ref MapReader? Map(ReplaySectorReadDriver driver);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "files")]
    private static extern ref IFileSystem? Files(MapReader map);

    private static void ObserveFiles(MapReader? map, Action<string> opened)
    {
        // Before any sector read, use the existing directory scan to prepare the real archive layer.
        Assert.NotNull(map);
        ref var files = ref Files(map);
        Assert.Null(files);
        map.GetSectorCoordinates(static (_, _) => { });
        files = new ObservedFiles(Assert.IsAssignableFrom<IFileSystem>(files), opened);
    }

    private sealed class ObservedMap(IOfficialMapSourceProvider maps, ReplaySectorReadDriver reader,
        Action<string> opened, Action<string>? observe)
        : IOfficialMapSourceProvider, IReplaySectorReadDriver
    {
        private bool attached;

        public MapSource? GetOfficialMapSource()
        {
            observe?.Invoke("query");
            return maps.GetOfficialMapSource();
        }

        public void SetMapSource(MapSource value)
        {
            observe?.Invoke("deliver");
            reader.SetMapSource(value);
        }

        public void RequestSector(int x, int z) => reader.RequestSector(x, z);
        public IReadOnlyList<SectorResult> ReadSectors(IReadOnlyList<SectorCoordinate> sectors)
        {
            if (!attached)
            {
                ObserveFiles(Map(reader), opened);
                attached = true;
            }
            return reader.ReadSectors(sectors);
        }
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

    private sealed class Session : IModuleContext, IModuleLoggerRegistry, IModuleLogger,
        IOfficialMapSourceProvider, IReplayAppender, IDisposable
    {
        private readonly Stack<Action> cleanup = new();
        private readonly CancellationTokenSource stopping = new();
        internal readonly ConcurrentQueue<Exception> Errors = new();
        internal readonly List<byte[]> Records = [];
        internal readonly List<object?[]> Warnings = [];
        internal MapSource? Map { get; set; }
        internal int SourceQueries { get; private set; }

        public CancellationToken GetStoppingToken() => stopping.Token;
        public void ReportException(Exception error) => Errors.Enqueue(error);
        public void OnStop(Action stop) => cleanup.Push(stop);
        public IModuleLoggerRegistry GetDiagnostics() => this;

        internal LinkEts2Nav.Map.GameDataManager Start() =>
            LinkEts2Nav.Map.GameDataManager.Start(this, this, this);

        internal LinkEts2Nav.Map.GameDataManager StartReplay(Action<string> opened, Action<string>? observe = null)
        {
            var driver = new ObservedMap(this, new ReplaySectorReadDriver(cleanup.Push), opened, observe);
            return new(this, Register("GameDataManager"), driver, _ => driver, cleanup.Push);
        }

        internal LinkEts2Nav.Map.GameDataManager StartReplay() =>
            LinkEts2Nav.Map.GameDataManager.StartReplay(this, this, this);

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
