using System.Numerics;
using System.Threading.Channels;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Runtime;

internal sealed record SpeechSimulationStart(string GamePath, string[] GameLog, Vector3 Center)
{
    internal const int Seed = 432917;
    internal const float Radius = 2500;
}

internal sealed class SpeechRouteSimulation : IAsyncDisposable
{
    private readonly Channel<int> targets = Channel.CreateBounded<int>(1);
    private readonly Channel<SpeechSampleBatch> batches = Channel.CreateBounded<SpeechSampleBatch>(1);
    private readonly CancellationTokenSource stop;
    private readonly Task worker;
    private static SpeechSimulationStart? current;

    internal static SpeechSimulationStart? Current
    {
        get => Volatile.Read(ref current);
        set => Volatile.Write(ref current, value);
    }

    internal SpeechRouteSimulation(SpeechSimulationStart start, CancellationToken token)
    {
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        worker = Task.Run(() => Run(start, stop.Token));
    }

    internal async Task<SpeechSampleBatch> SampleAsync(int total, CancellationToken token)
    {
        await targets.Writer.WriteAsync(total, token);
        return await batches.Reader.ReadAsync(token);
    }

    private void Run(SpeechSimulationStart start, CancellationToken token)
    {
        Exception? error = null;
        try
        {
            int count = targets.Reader.ReadAsync(token).AsTask().GetAwaiter().GetResult();
            using var mount = OfficialArchiveMount.FromGameLog(start.GamePath, start.GameLog);
            using var data = GameDataManager.FromMountedArchives(mount);
            int routes = 0, lastTotal = 0;
            var counts = new Dictionary<(string Text, SpeechTemplateUse Template), long>();
            int result = RandomRouteAudit.Run(new(data), start.Center, SpeechSimulationStart.Radius, count,
                SpeechSimulationStart.Seed, output: null, cues =>
                {
                    foreach (var cue in cues)
                    {
                        if (cue.Content?.Template is not { } use || use.Resolve().OfType<MoreSpeechValues.CustomInstruction>().Any())
                            throw new InvalidDataException("Simulated announcement has no template: " + cue.Text);
                        var key = (cue.Text, use);
                        counts[key] = checked(counts.GetValueOrDefault(key) + 1);
                    }
                    if (++routes < count) return count;
                    var batch = new SpeechSampleBatch(routes - lastTotal,
                        counts.Select(row => new TemplateHeat(row.Key.Text, row.Key.Template, row.Value)).ToArray());
                    batches.Writer.WriteAsync(batch, token).AsTask().GetAwaiter().GetResult();
                    counts.Clear();
                    lastTotal = count;
                    count = targets.Reader.ReadAsync(token).AsTask().GetAwaiter().GetResult();
                    return count;
                }, token, message => System.Diagnostics.Trace.WriteLine(message));
            error = new InvalidDataException($"Speech route simulation ended before completing its next batch (status {result}).");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception cause) when (cause is not OutOfMemoryException) { error = cause; }
        finally
        {
            batches.Writer.TryComplete(error);
            targets.Writer.TryComplete(error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await worker; }
        finally { stop.Dispose(); }
    }
}
