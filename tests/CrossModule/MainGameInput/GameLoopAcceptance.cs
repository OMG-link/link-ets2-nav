using System.IO.Pipes;
using LinkEts2Nav.Input;

namespace LinkEts2Nav.Tests;

internal static class GameLoopAcceptance
{
    internal static void Run()
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var directory = Directory.CreateTempSubdirectory("GameLoop-");
        var path = Path.Combine(directory.FullName, "game.log.txt");
        var name = $"LinkEts2Nav.Main.Test.{Guid.NewGuid():N}";
        var sessions = 0;
        try
        {
            File.WriteAllText(path, "Loading save. History\n");
            NavigationSession.Run(exit.Token, session =>
            {
                if (++sessions == 3)
                {
                    exit.Cancel();
                    return;
                }

                var ready = new ManualResetEventSlim();
                session.OnStop(ready.Dispose);
                var copies = 0;
                GameInputFrame.Copying = () =>
                {
                    if (++copies == 2) ready.Set();
                };

                var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                session.OnStop(pipe.Dispose);
                var input = new GameInputSession(session.Stopping, session.ReportException, session.OnStop, name);
                session.StartGameLoop(input);
                Check.Wait(pipe.WaitForConnectionAsync(exit.Token));
                pipe.Write(GameSample.Full(userDirectory: directory.FullName));
                // Both sessions must get past their first frame without replaying historical saves.
                Check.Wait(ready);

                if (sessions == 1)
                    File.AppendAllText(path, "Loading save. New\n");
                else
                {
                    pipe.Disconnect();
                    Check.Wait(pipe.WaitForConnectionAsync(exit.Token));
                    // No snapshot on this connection. Main must still consume the reconnect event.
                }
            });
            Check.Equal(3, sessions);
            Console.WriteLine("Main loop restarted on a new save and on reconnect before the first snapshot.");
        }
        finally
        {
            GameInputFrame.Copying = null;
            File.Delete(path);
            directory.Delete();
        }
    }
}
