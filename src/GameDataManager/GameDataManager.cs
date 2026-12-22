using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using System.Buffers.Binary;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace LinkEts2Nav.Map;

public interface ISectorLoadRequester
{
    void RequestSector(int x, int z);
}

public interface ISectorLoadCallbackRegistry
{
    IDisposable? RegisterSectorLoaded(int x, int z, Action callback);
}

public sealed class GameDataManager : ISectorLoadRequester, ISectorLoadCallbackRegistry, IReplayState, IReplayInput
{
    public const string ModuleName = "GameDataManager";
    private readonly ISectorReadDriver reader;
    private readonly IReplayAppender recorder;
    private readonly IModuleLogger log;
    private readonly IOfficialMapSourceProvider maps;
    private readonly object gate = new();
    private readonly HashSet<SectorCoordinate> requested = [];
    private readonly HashSet<SectorCoordinate> loaded = [];
    private readonly List<SectorCoordinate> loadedInOrder = [];
    private List<SectorResult> pending = [];
    private readonly LinkedList<Registration> waiting = [];
    private readonly Queue<Registration> notifications = new();
    private MapSource? mapSource;
    private bool restoreAttempted;
    private bool stopped;
    private int activeCallbacks;

    internal GameDataManager(IReplayAppender recorder, IModuleLogger log, IOfficialMapSourceProvider maps,
        Func<Action<IReadOnlyList<SectorResult>>, ISectorReadDriver> startReader, Action<Action> onStop)
    {
        this.recorder = recorder;
        this.log = log;
        this.maps = maps;
        reader = startReader(Submit);
        onStop(Stop);
    }

    public static GameDataManager Start(CancellationToken stopping, Action<Exception> reportException,
        Action<Action> onStop, IReplayAppender recorder, IModuleLoggerRegistry diagnostics, IOfficialMapSourceProvider maps)
    {
        ArgumentNullException.ThrowIfNull(reportException);
        return new(recorder, RegisterLog(onStop, recorder, diagnostics, maps), maps,
            submit => new ThreadedSectorReadDriver(stopping, reportException, submit, onStop), onStop);
    }

    public static GameDataManager StartReplay(Action<Action> onStop, IReplayAppender recorder,
        IModuleLoggerRegistry diagnostics, IOfficialMapSourceProvider maps) =>
        new(recorder, RegisterLog(onStop, recorder, diagnostics, maps), maps, _ => new ReplaySectorReadDriver(onStop), onStop);

    private static IModuleLogger RegisterLog(Action<Action> onStop, IReplayAppender recorder,
        IModuleLoggerRegistry diagnostics, IOfficialMapSourceProvider maps)
    {
        ArgumentNullException.ThrowIfNull(onStop);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(maps);
        return diagnostics.Register(ModuleName);
    }

    private IReplaySectorReadDriver ReplayReader => reader as IReplaySectorReadDriver
        ?? throw new InvalidOperationException("本轮会话不支持回放读取。");

    void ISectorLoadRequester.RequestSector(int x, int z)
    {
        lock (gate)
        {
            var coordinate = new SectorCoordinate(x, z);
            if (!stopped && !loaded.Contains(coordinate) && requested.Add(coordinate))
                reader.RequestSector(x, z);
        }
    }

    IDisposable? ISectorLoadCallbackRegistry.RegisterSectorLoaded(int x, int z, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (gate)
        {
            if (stopped) return null;
            var coordinate = new SectorCoordinate(x, z);
            if (!loaded.Contains(coordinate))
            {
                var registration = new Registration(this, coordinate, callback);
                registration.Link = waiting.AddLast(registration);
                return registration;
            }
            activeCallbacks++;
        }
        Invoke(callback);
        return null;
    }

    // Observe the actual entry on this instance, even when there is no sector to publish.
    internal Action? FrameSynchronizing { get; set; }

    public void SynchronizeFrame()
    {
        FrameSynchronizing?.Invoke();
        List<SectorResult> results;
        lock (gate)
        {
            if (stopped) return;
            results = pending;
            pending = [];
        }

        DeliverMapSource();
        if (results.Count > 0)
        {
            var coordinates = Receive(results, notify: true);
            if (coordinates.Length > 0)
                recorder.AppendData(ModuleName, Encode(coordinates));
        }
        DrainNotifications();
    }

    ReadOnlyMemory<byte> IReplayState.CaptureKeyframe()
    {
        lock (gate) return SectorKeyframe.Encode(mapSource, Encode(loadedInOrder));
    }

    void IReplayState.RestoreReplayKeyframe(ReadOnlyMemory<byte> data)
    {
        var replay = ReplayReader;
        var (source, sectors) = SectorKeyframe.Decode(data);
        var coordinates = Decode(sectors);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            if (restoreAttempted || mapSource is not null || loaded.Count != 0 || pending.Count != 0 ||
                waiting.Count != 0 || requested.Count != 0)
                throw new InvalidOperationException("完整恢复要求使用空白的 GDM。");
            restoreAttempted = true;
        }

        if (source is { } savedSource)
            replay.SetMapSource(savedSource);
        if (coordinates.Length > 0)
            Receive(replay.ReadSectors(coordinates), notify: false);

        lock (gate) mapSource = source;
    }

    bool IReplayState.CheckReplayKeyframe(ReadOnlyMemory<byte> data)
    {
        var (source, sectors) = SectorKeyframe.Decode(data);
        var coordinates = Decode(sectors);
        var expected = coordinates.ToHashSet();
        bool sourceMatches;
        SectorCoordinate[] missing;
        SectorCoordinate[] extra;
        lock (gate)
        {
            sourceMatches = SectorKeyframe.EqualSource(source, mapSource);
            missing = coordinates.Where(c => !loaded.Contains(c)).ToArray();
            extra = loadedInOrder.Where(c => !expected.Contains(c)).ToArray();
        }
        if (sourceMatches && missing.Length == 0 && extra.Length == 0)
            return true;

        log.Write(DiagnosticLevel.Warning, "GDM 关键帧存在差异。地图来源{Source}，缺少区块 {Missing}，多余区块 {Extra}。",
            sourceMatches ? "一致" : "不一致",
            string.Join(", ", missing.Select(FormatCoordinate)), string.Join(", ", extra.Select(FormatCoordinate)));
        return false;
    }

    void IReplayInput.AcceptReplayInput(ReadOnlyMemory<byte> data)
    {
        var replay = ReplayReader;
        var coordinates = Decode(data);
        if (coordinates.Length == 0) throw new InvalidDataException("GDM 回放输入中的区块列表为空。");
        lock (gate)
        {
            var queued = pending.Select(result => result.Coordinate).ToHashSet();
            foreach (var coordinate in coordinates)
                if (loaded.Contains(coordinate) || queued.Contains(coordinate))
                    throw new InvalidDataException($"GDM 回放输入重复提交区块 {coordinate}。");
        }
        Submit(replay.ReadSectors(coordinates));
    }

    private void DeliverMapSource()
    {
        // Both plugin frames and replay restore run on the session's frame thread.
        if (mapSource is not null || maps.GetOfficialMapSource() is not { } source) return;
        reader.SetMapSource(source);
        lock (gate) mapSource = source;
    }

    private void Submit(IReadOnlyList<SectorResult> results)
    {
        lock (gate)
        {
            if (!stopped) pending.AddRange(results);
        }
    }

    private SectorCoordinate[] Receive(IReadOnlyList<SectorResult> results, bool notify)
    {
        var coordinates = results.Select(result => result.Coordinate).ToArray();
        lock (gate)
        {
            if (stopped) return [];
            var batch = coordinates.ToHashSet();
            if (batch.Count != coordinates.Length || batch.Overlaps(loaded))
                throw new InvalidDataException("GDM 收到重复提交的区块。");

            // This version consumes the component payload here and retains only the loaded coordinates.
            loaded.UnionWith(batch);
            loadedInOrder.AddRange(coordinates);
            if (notify)
            {
                for (var link = waiting.First; link is not null;)
                {
                    var next = link.Next;
                    var registration = link.Value;
                    if (batch.Contains(registration.Coordinate))
                    {
                        waiting.Remove(link);
                        registration.Link = null;
                        notifications.Enqueue(registration);
                    }
                    link = next;
                }
            }
        }
        return coordinates;
    }

    private void DrainNotifications()
    {
        while (true)
        {
            Action? callback;
            lock (gate)
            {
                if (!notifications.TryDequeue(out var registration)) return;
                callback = registration.Callback;
                registration.Callback = null;
                if (callback is null) continue;
                activeCallbacks++;
            }
            Invoke(callback);
        }
    }

    private void Invoke(Action callback)
    {
        try { callback(); }
        finally
        {
            lock (gate)
            {
                activeCallbacks--;
                Monitor.PulseAll(gate);
            }
        }
    }

    private void Stop()
    {
        lock (gate)
        {
            stopped = true;
            pending.Clear();
            foreach (var registration in waiting)
            {
                registration.Callback = null;
                registration.Link = null;
            }
            waiting.Clear();
            foreach (var registration in notifications)
                registration.Callback = null;
            notifications.Clear();
            while (activeCallbacks != 0) Monitor.Wait(gate);
            requested.Clear();
            loaded.Clear();
            loadedInOrder.Clear();
            mapSource = null;
        }
    }

    private sealed class Registration(GameDataManager owner, SectorCoordinate coordinate, Action callback) : IDisposable
    {
        internal SectorCoordinate Coordinate { get; } = coordinate;
        internal Action? Callback { get; set; } = callback;
        internal LinkedListNode<Registration>? Link { get; set; }

        public void Dispose()
        {
            lock (owner.gate)
            {
                Callback = null;
                if (Link is not { } link) return;
                owner.waiting.Remove(link);
                Link = null;
            }
        }
    }

    private static string FormatCoordinate(SectorCoordinate coordinate) => $"({coordinate.X}, {coordinate.Z})";

    private static byte[] Encode(IReadOnlyList<SectorCoordinate> coordinates)
    {
        var data = new byte[checked(4 + coordinates.Count * 8)];
        BinaryPrimitives.WriteInt32LittleEndian(data, coordinates.Count);
        for (var i = 0; i < coordinates.Count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4 + i * 8), coordinates[i].X);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + i * 8), coordinates[i].Z);
        }
        return data;
    }

    private static SectorCoordinate[] Decode(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        if (span.Length < 4 || (span.Length - 4) % 8 != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(span) != (span.Length - 4) / 8)
            throw new InvalidDataException("GDM 回放区块列表格式无效。");

        var coordinates = new SectorCoordinate[(span.Length - 4) / 8];
        var unique = new HashSet<SectorCoordinate>();
        for (var i = 0; i < coordinates.Length; i++)
        {
            var coordinate = new SectorCoordinate(BinaryPrimitives.ReadInt32LittleEndian(span[(4 + i * 8)..]),
                BinaryPrimitives.ReadInt32LittleEndian(span[(8 + i * 8)..]));
            if (!unique.Add(coordinate))
                throw new InvalidDataException($"GDM 回放区块列表含重复坐标 {coordinate}。");
            coordinates[i] = coordinate;
        }
        return coordinates;
    }
}
