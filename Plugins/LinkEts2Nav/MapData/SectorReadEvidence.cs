using System.Runtime.ExceptionServices;
using TruckLib.ScsMap;
namespace LinkEts2Nav.Map;

internal enum SectorReadKind { Requested, Read, Empty, MemoryHit }
internal sealed record SectorReadObservation(SectorCoordinate Sector, string Source, SectorReadKind Kind, string? Failure = null);

/// <summary>TruckLib catches sector parsing failures. Observe only this synchronous reader's thread and active sector.</summary>
internal sealed class SectorReadEvidence:IDisposable
{
    private static readonly AsyncLocal<Action<SectorReadObservation>?> sink = new();
    private readonly string? source;
    private string? currentFailure;
    private readonly int thread=Environment.CurrentManagedThreadId;
    private SectorCoordinate? current;
    private bool observing;
    private readonly Dictionary<SectorCoordinate,string> failures=[];
    public IReadOnlyDictionary<SectorCoordinate,string> Failures=>failures;
    public SectorReadEvidence(string? source = null)
    {
        this.source = source;
        AppDomain.CurrentDomain.FirstChanceException += Observe;
    }

    internal static IDisposable Capture(Action<SectorReadObservation> record)
    {
        var capture = new CaptureScope(sink.Value);
        sink.Value = record;
        return capture;
    }

    private sealed class CaptureScope(Action<SectorReadObservation>? previous) : IDisposable
    {
        public void Dispose() => sink.Value = previous;
    }

    internal static void Record(SectorCoordinate sector, string source, SectorReadKind kind, string? failure = null)
        => sink.Value?.Invoke(new(sector, source, kind, failure));

    public void Begin(SectorCoordinate sector)
    {
        End();
        current = sector;
    }

    public void End()
    {
        if (current is { } sector && source is not null) Record(sector, source, SectorReadKind.Read, currentFailure);
        current = null;
        currentFailure = null;
    }

    private void Observe(object? sender,FirstChanceExceptionEventArgs args)
    {
        if(observing||Environment.CurrentManagedThreadId!=thread||current is not {} sector)return;
        observing=true;
        try
        {
            bool inSector=new System.Diagnostics.StackTrace().GetFrames()?.Any(f=>
                f.GetMethod() is {} method&&method.DeclaringType==typeof(TruckLib.ScsMap.Map)
                    &&method.Name is "ReadSector" or "ReadSectors")==true;
            if (inSector)
            {
                currentFailure ??= args.Exception.GetType().Name + ": " + args.Exception.Message;
                failures.TryAdd(sector, currentFailure);
            }
        }
        catch { /* The observer must never change the native exception's propagation. */ }
        finally { observing=false; }
    }
    public void Dispose()
    {
        AppDomain.CurrentDomain.FirstChanceException -= Observe;
        End();
    }
}

/// <summary>A partially parsed map window cannot be published or retried as a resource I/O failure.</summary>
public sealed class MapSectorReadException(IReadOnlyDictionary<SectorCoordinate,string> failures)
    :Exception("Map sector parsing did not complete: "+string.Join("; ",failures.Select(p=>$"{p.Key}: {p.Value}")))
{
    public IReadOnlyDictionary<SectorCoordinate,string> Failures {get;}=new System.Collections.ObjectModel.ReadOnlyDictionary<SectorCoordinate,string>(failures.ToDictionary());
}
