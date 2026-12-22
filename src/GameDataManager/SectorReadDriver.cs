using TruckLib;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace LinkEts2Nav.Map;

internal readonly record struct SectorCoordinate(int X, int Z);
internal sealed record SectorResult(SectorCoordinate Coordinate, List<Prefab> Prefabs, List<Road> Roads, List<Node> Nodes);

internal interface ISectorReadDriver
{
    void SetMapSource(MapSource source);
    void RequestSector(int x, int z);
}

internal interface IReplaySectorReadDriver : ISectorReadDriver
{
    IReadOnlyList<SectorResult> ReadSectors(IReadOnlyList<SectorCoordinate> sectors);
}

internal sealed class ThreadedSectorReadDriver : ISectorReadDriver
{
    private readonly object gate = new();
    private readonly Queue<SectorCoordinate> requests = new();
    private readonly CancellationTokenSource stopping;
    private readonly CancellationTokenRegistration wakeOnStop;
    private readonly Thread worker;
    private readonly Func<IFileSystem, IFileSystem>? wrapSectorFiles;
    private MapReader? map;
    private bool stopped;

    internal ThreadedSectorReadDriver(CancellationToken stopping, Action<Exception> reportException,
        Action<IReadOnlyList<SectorResult>> submit, Action<Action> onStop,
        Func<IFileSystem, IFileSystem>? wrapSectorFiles = null)
    {
        this.wrapSectorFiles = wrapSectorFiles;
        this.stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        wakeOnStop = this.stopping.Token.Register(() =>
        {
            lock (gate) Monitor.PulseAll(gate);
        });
        worker = new Thread(() => Run(reportException, submit)) { Name = "GDM sector reader" };
        worker.Start();
        onStop(Stop);
    }

    private void Run(Action<Exception> reportException, Action<IReadOnlyList<SectorResult>> submit)
    {
        var token = stopping.Token;
        try
        {
            while (true)
            {
                SectorCoordinate coordinate;
                MapReader reader;
                lock (gate)
                {
                    while (!token.IsCancellationRequested && (map is null || requests.Count == 0))
                        Monitor.Wait(gate);
                    token.ThrowIfCancellationRequested();
                    reader = map!;
                    coordinate = requests.Dequeue();
                }

                var result = reader.LoadSector(coordinate);
                token.ThrowIfCancellationRequested();
                submit([result]);
            }
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == token)
        {
        }
        catch (Exception error)
        {
            reportException(error);
        }
    }

    private void Stop()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
        }
        stopping.Cancel();
        worker.Join();
        wakeOnStop.Dispose();
        stopping.Dispose();
        lock (gate)
        {
            requests.Clear();
            map?.Dispose();
            map = null;
        }
    }

    public void SetMapSource(MapSource source)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            map = new MapReader(source, stopping.Token, wrapSectorFiles);
            Monitor.PulseAll(gate);
        }
    }

    public void RequestSector(int x, int z)
    {
        lock (gate)
        {
            if (stopped) return;
            requests.Enqueue(new(x, z));
            Monitor.PulseAll(gate);
        }
    }
}

internal sealed class ReplaySectorReadDriver : IReplaySectorReadDriver
{
    private readonly object gate = new();
    private MapReader? map;
    private bool stopped;

    private readonly Func<IFileSystem, IFileSystem>? wrapSectorFiles;

    internal ReplaySectorReadDriver(Action<Action> onStop, Func<IFileSystem, IFileSystem>? wrapSectorFiles = null)
    {
        this.wrapSectorFiles = wrapSectorFiles;
        onStop(Stop);
    }

    public void RequestSector(int x, int z) { }

    public void SetMapSource(MapSource source)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            map = new MapReader(source, CancellationToken.None, wrapSectorFiles);
        }
    }

    internal IReadOnlyList<SectorCoordinate> GetSectorCoordinates(Action<string, int> reportDirectory)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            return (map ?? throw new InvalidOperationException("缺少地图来源。")).GetSectorCoordinates(reportDirectory);
        }
    }

    public IReadOnlyList<SectorResult> ReadSectors(IReadOnlyList<SectorCoordinate> sectors)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            if (sectors.Count == 0) return [];
            var first = sectors[0];
            var reader = map ?? throw new InvalidOperationException($"无法读取区块 ({first.X}, {first.Z})，缺少地图来源。");
            var results = new List<SectorResult>(sectors.Count);
            foreach (var coordinate in sectors)
                results.Add(reader.LoadSector(coordinate));
            return results;
        }
    }

    private void Stop()
    {
        lock (gate)
        {
            stopped = true;
            map?.Dispose();
            map = null;
        }
    }
}
