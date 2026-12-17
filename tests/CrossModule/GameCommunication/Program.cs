using LinkEts2Nav.Input;

if (args.Length is < 1 or > 2)
    throw new ArgumentException("Expected a pipe name and an optional probe mode.");

var mode = args.ElementAtOrDefault(1);
var pauseAfterPartialRead = mode == "pause-partial";
using var stopping = new CancellationTokenSource();
using var readGate = new ManualResetEventSlim(mode is not ("paused" or "fail-on-stop" or "pause-partial"));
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
var worker = Task.Run(() => receiver.RunAsync(
    () =>
    {
        Console.WriteLine("connected");
        if (!pauseAfterPartialRead)
            readGate.Wait();
        if (mode == "fail-on-stop")
            throw new IOException("Receiver probe failure during shutdown.");
    },
    payload => Console.WriteLine($"message {Convert.ToHexString(payload.Span)}"),
    stopping.Token,
    error =>
    {
        failed = true;
        Console.WriteLine($"error {error.GetType().Name} {error.Message}");
    }));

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
