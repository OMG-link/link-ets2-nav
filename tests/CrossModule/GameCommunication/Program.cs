using LinkEts2Nav.Input;
using System.Text.Json;

if (args is ["--check-decoder-atomicity"])
{
    DecoderAtomicity.Check();
    return 0;
}

if (args.Length is < 1 or > 2)
    throw new ArgumentException("Expected a pipe name and an optional probe mode.");

var mode = args.ElementAtOrDefault(1);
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
var worker = Task.Run(() => decodeGameState
    ? stateReceiver.RunAsync(Connected, Disconnected, Accepted, stopping.Token, Report)
    : receiver.RunAsync(Connected, () => { },
        message => Console.WriteLine($"message {Convert.ToHexString(message.Payload.Span)}"),
        stopping.Token, Report));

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

void Disconnected() => Console.WriteLine(stateReceiver.State is null ? "disconnected" : "stale state");

void Accepted(GamePipeMessage message, GameFine? fine)
{
    var wire = message.Payload.Length <= 100 ? Convert.ToHexString(message.Payload.Span) : "";
    var mask = message.Type == 0x11 ? message.Payload.Span[0] : 0;
    var partial = message.Type == 0x11 ? message.Payload.Span[1] : 0;
    Console.WriteLine(JsonSerializer.Serialize(new { message.Type, Wire = wire, Mask = mask, Partial = partial,
        Size = message.Payload.Length + 2, State = stateReceiver.State, Fine = fine }));
}

void Report(Exception error)
{
    failed = true;
    Console.WriteLine($"error {error.GetType().Name} {error.Message}");
}
