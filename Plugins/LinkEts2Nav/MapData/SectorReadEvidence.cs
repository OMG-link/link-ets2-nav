using System.Runtime.ExceptionServices;
using TruckLib.ScsMap;
namespace LinkEts2Nav.Map;

internal enum SectorReadKind { Requested, Read, Empty, MemoryHit }
internal sealed record SectorReadObservation(SectorCoordinate Sector, string Source, SectorReadKind Kind, string? Failure = null);

/// <summary>TruckLib catches sector parsing failures. Observe only this synchronous reader's thread and active sector.</summary>
internal sealed class SectorReadEvidence:IDisposable
{
    private readonly Action<SectorReadObservation>? report;
    private readonly string? source;
    private string? currentFailure;
    private readonly int thread=Environment.CurrentManagedThreadId;
    private SectorCoordinate? current;
    private bool observing;
    private readonly Dictionary<SectorCoordinate,string> failures=[];
    public IReadOnlyDictionary<SectorCoordinate,string> Failures=>failures;
    public SectorReadEvidence(string? source = null, Action<SectorReadObservation>? report = null)
    {
        this.source = source;
        this.report = report;
        AppDomain.CurrentDomain.FirstChanceException += Observe;
    }

    public void Begin(SectorCoordinate sector)
    {
        End();
        current = sector;
    }

    public void End()
    {
        var sector = current;
        var failure = currentFailure;
        current = null;
        currentFailure = null;
        if (sector is { } coordinate && source is not null) report?.Invoke(new(coordinate, source, SectorReadKind.Read, failure));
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
