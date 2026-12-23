using System.Diagnostics;
using LinkEts2Nav.Input;

namespace LinkEts2Nav.Tests;

internal static class NativeSamples
{
    internal static IEnumerable<byte[]> Read(string directory, string name)
    {
        using var reader = new BinaryReader(File.OpenRead(Path.Combine(directory, name + ".bin")));
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            var length = reader.ReadInt32();
            if (length is < 2 or > 128 * 1024)
                throw new InvalidDataException($"Invalid message length in {name}.");
            var bytes = new byte[length];
            reader.BaseStream.ReadExactly(bytes);
            yield return bytes;
        }
    }

    internal static void VerifyCapacity(string directory)
    {
        using var messages = Read(directory, "v3-capacity-and-indices").GetEnumerator();
        using var pipe = new GamePipeSession();
        var session = pipe.Session;
        pipe.Connect();
        Check.Equal(true, messages.MoveNext());
        pipe.Enqueue(messages.Current);
        session.SynchronizeFrame();
        var first = Check.Present(session.Frame);
        Check.Equal(1413, Check.Present(first.Telemetry.Channels).Count);
        Check.Equal(6001, Check.Present(first.Route.Value).Count);
        Check.Equal(41, Check.Present(first.Lights.Value).Count);
        Check.Equal(14u, Check.Present(first.Trailer(0).Value).Attributes[new(0x1E)]);

        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        session.SynchronizeFrame();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = Stopwatch.GetElapsedTime(start);
        var second = Check.Present(session.Frame);
        Check.Distinct(first.Telemetry.Channels, second.Telemetry.Channels);
        Check.Distinct(first.Route.Value, second.Route.Value);
        Check.Distinct(first.Lights.Value, second.Lights.Value);
        Check.Distinct(first.Job.Value!.Attributes, second.Job.Value!.Attributes);
        Console.WriteLine($"Native pressure frame copy: {elapsed.TotalMicroseconds:F1} us, {bytes:N0} bytes.");

        while (messages.MoveNext())
            pipe.Enqueue(messages.Current);
        session.SynchronizeFrame();
        var updated = Check.Present(session.Frame);
        Check.Equal(230f, updated.Telemetry.Speed.Value);
        Check.Sequence(Check.Present(first.Route.Value).Skip(1), Check.Present(updated.Route.Value));
        Check.Equal(2u, Check.Present(updated.Lights.Value)[1].State);
        Check.Equal(6.25f, Check.Present(updated.Lights.Value)[1].TimeRemaining);
        Check.Equal(new Reported<float?>(true, null), updated.Telemetry.TrailerWheelSteering(0, 2));
        Check.Equal(602.25f, updated.Telemetry.TrailerWheelSteering(0, 1).Value);
        Check.Equal(601.25f, updated.Telemetry.TrailerWheelSteering(1, 1).Value);
        Check.Equal(first.Telemetry.TrailerWheelSteering(0, 13), updated.Telemetry.TrailerWheelSteering(0, 13));
        Check.Equal(6u, Check.Present(updated.Trailer(0).Value).Attributes[new(0x1E)]);
        Check.Equal(0, Check.Present(updated.Trailer(1).Value).Attributes.Count);
        Check.Equal(new Reported<GameConfiguration?>(true, null), updated.Trailer(2));
    }
}
