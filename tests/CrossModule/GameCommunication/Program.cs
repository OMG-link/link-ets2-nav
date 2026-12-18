using LinkEts2Nav.Input;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

if (args is ["--check-decoder-atomicity"])
{
    try
    {
        DecoderAtomicity.Check();
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error);
        return 1;
    }
}

if (args.Length is < 1 or > 2)
    throw new ArgumentException("Expected a pipe name and an optional probe mode.");

var mode = args.ElementAtOrDefault(1);
var samplePath = Environment.GetEnvironmentVariable("LINK_ETS2_NAV_GAME_SAMPLE");
using var sample = samplePath is null ? null : new BinaryWriter(File.Create(samplePath));
var jsonOptions = new JsonSerializerOptions();
jsonOptions.Converters.Add(new ProbeTelemetryJson());
var pauseAfterPartialRead = mode is "pause-partial" or "state-partial";
var decodeGameState = mode is "state" or "state-partial";
using var stopping = new CancellationTokenSource();
using var readGate = new ManualResetEventSlim(!pauseAfterPartialRead && mode is not ("paused" or "fail-on-stop"));
var receiver = new GamePipeReceiver(args[0])
{
    IncompleteMessageRead = length =>
    {
        if (!pauseAfterPartialRead || readGate.IsSet)
            return;

        Console.WriteLine($"partial {length}");
        readGate.Wait(stopping.Token);
    }
};
var failed = false;
Console.WriteLine("ready");
var stateReceiver = new GameStateReceiver(receiver);
var profiledDecoder = mode == "state-profile" ? new GameStateDecoder() : null;
var worker = Task.Run(() =>
{
    if (profiledDecoder is not null)
        return receiver.RunAsync(Connected, () =>
        {
            profiledDecoder.Reset();
            Disconnected();
        }, AcceptProfiled, stopping.Token, Report);
    return decodeGameState
        ? stateReceiver.RunAsync(Connected, Disconnected, (message, gameEvent) => Accepted(message, gameEvent), stopping.Token, Report)
        : receiver.RunAsync(Connected, () => { },
            message => Console.WriteLine($"message {Convert.ToHexString(message.Payload.Span)}"),
            stopping.Token, Report);
});

while (true)
{
    var input = Task.Run(Console.ReadLine);
    if (await Task.WhenAny(input, worker) == worker)
        break;

    if ((await input)?.TrimStart('\uFEFF') == "resume")
        readGate.Set();
    else
    {
        stopping.Cancel();
        readGate.Set();
        break;
    }
}

await worker;
Console.WriteLine("stopped");
return failed ? 1 : 0;

void Connected()
{
    Console.WriteLine("connected");
    if (!pauseAfterPartialRead)
        readGate.Wait();
    if (mode == "fail-on-stop")
        throw new IOException("Receiver probe failure during shutdown.");
}

GameState? CurrentState() => profiledDecoder is { } decoder ? decoder.State : stateReceiver.State;

void Disconnected() => Console.WriteLine(CurrentState() is null ? "disconnected" : "stale state");

void AcceptProfiled(GamePipeMessage message)
{
    var decoder = profiledDecoder!;
    var before = decoder.State;
    var channels = before?.Telemetry.Channels;
    var route = before?.Route.Value;
    var lights = before?.Lights.Value;
    var start = Stopwatch.GetTimestamp();
    var allocated = GC.GetAllocatedBytesForCurrentThread();
    var gameEvent = decoder.Commit(decoder.DecodeAndValidate(message));
    var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    var elapsed = Stopwatch.GetElapsedTime(start);
    var state = decoder.State;
    Accepted(message, gameEvent, new
    {
        Nanoseconds = elapsed.TotalNanoseconds, Bytes = bytes,
        SameState = ReferenceEquals(before, state),
        SameChannels = ReferenceEquals(channels, state?.Telemetry.Channels),
        SameRoute = ReferenceEquals(route, state?.Route.Value),
        SameLights = ReferenceEquals(lights, state?.Lights.Value)
    });
}

void Accepted(GamePipeMessage message, GameEvent? gameEvent, object? profile = null)
{
    if (sample is not null)
    {
        sample.Write(message.Payload.Length + 2);
        sample.Write((byte)3);
        sample.Write(message.Type);
        sample.Write(message.Payload.Span);
    }
    var wire = message.Payload.Length <= 100 ? Convert.ToHexString(message.Payload.Span) : "";
    var mask = message.Type == 0x11 ? message.Payload.Span[0] : 0;
    var partial = message.Type == 0x11 ? message.Payload.Span[1] : 0;
    var state = CurrentState();
    var observed = state is null ? null : new
    {
        state.Telemetry, state.Route, state.Lights, state.Game,
        Truck = TruckName(state),
        Vehicles = state.Vehicles?.Select(pair => new { Id = pair.Key, Available = pair.Value is not null, Attributes = Attributes(pair.Value) }),
        Job = new { state.Job.Known, Available = state.Job.Value is not null, Attributes = Attributes(state.Job.Value) }
    };
    Console.WriteLine(JsonSerializer.Serialize(new { message.Type, Wire = wire, Mask = mask, Partial = partial,
        Size = message.Payload.Length + 2, State = observed, Fine = gameEvent as GameFine,
        Event = (object?)gameEvent, Profile = profile }, jsonOptions));
}

static Reported<string?> TruckName(GameState state)
{
    if (state.Vehicles is null || !state.Vehicles.TryGetValue(0, out var truck))
        return default;
    if (truck is null)
        return new(true, null);
    if (truck.Attributes.Count == 0)
        return new(true, "");
    return new(true, truck.Attributes.TryGetValue(new(10), out var name) ? (string?)name : null);
}

static object? Attributes(GameConfiguration? configuration) => configuration?.Attributes.Select(pair =>
    new { pair.Key.Id, pair.Key.Index, pair.Value });

void Report(Exception error)
{
    failed = true;
    Console.WriteLine($"error {error.GetType().Name} {error.Message}");
}

internal sealed class ProbeTelemetryJson : JsonConverter<GameTelemetry>
{
    public override GameTelemetry Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, GameTelemetry telemetry, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, new
        {
            telemetry.SimulationTime, telemetry.Paused, telemetry.PausedSimulationTime, telemetry.RenderTime,
            telemetry.Speed, telemetry.Placement,
            Channels = telemetry.Channels?.Select(pair => new { pair.Key.Id, pair.Key.Trailer, pair.Key.Index, pair.Value })
        }, options);
}
