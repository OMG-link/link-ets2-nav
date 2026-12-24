using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using LinkEts2Nav;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using Replay.Tests;
using static Main.Tests.RerecordInputTests;

namespace Main.Tests;

[CollectionDefinition(nameof(ConsoleOutputCollection), DisableParallelization = true)]
public sealed class ConsoleOutputCollection;

[Collection(nameof(ConsoleOutputCollection))]
[SupportedOSPlatform("windows")]
public sealed class RerecordCommandTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancelledCommandReportsItsResultAndOnlyMentionsAnOutputItCreated(bool afterOutput, bool failDuringStop)
    {
        var directory = Directory.CreateTempSubdirectory("rerecord-cancel-");
        var originalError = Console.Error;
        using var captured = new StringWriter();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            var source = Path.Combine(directory.FullName, "source.log");
            var output = Path.Combine(directory.FullName, "rerecorded.log");
            var sourceRows = Enumerable.Range(1, 150).Select(i => End(i));
            if (failDuringStop)
            {
                // Each frame emits a warning, including those buffered beyond the last disk write.
                var input = GameReplayData.EncodeFrame([], [new(GameLogInputKind.History, "[ufs] dlc pool: 1 packs")]);
                var entries = Entries((GameInputSession.ModuleName, input));
                sourceRows = sourceRows.SelectMany(end => new[] { end with { Kind = RecordKind.Input, Entries = entries }, end });
            }
            Write(source, sourceRows.Prepend(Keyframe(0)));
            var history = Path.Combine(directory.CreateSubdirectory("Replay").FullName, "earlier.lnr");
            byte[] historyBytes = [1, 2, 3];
            File.WriteAllBytes(history, historyBytes);
            var historyTime = File.GetLastWriteTimeUtc(history);
            var sourceBytes = File.ReadAllBytes(source);
            var sourceTime = File.GetLastWriteTimeUtc(source);
            if (!afterOutput) cancellation.Cancel();
            Console.SetError(captured);
            var command = Task.Run(() => Program.Run(TestHost.Isolated(directory.FullName), false, null, null,
                new RerecordSession(source, output), cancellation), TestContext.Current.CancellationToken);

            FileStream? blocker = null;
            int exit;
            try
            {
                if (failDuringStop) blocker = await LockNextWrite(output, command);
                if (afterOutput && !failDuringStop)
                    Assert.True(await WaitForWrittenUnit(output, command, TestContext.Current.CancellationToken));
            }
            finally
            {
                cancellation.Cancel();
                using (blocker)
                    exit = await command.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            Assert.Equal(1, exit);
            var error = captured.ToString();
            if (failDuringStop)
            {
                var lastWarning = Regex.Match(error, @"\[(\d+)\] \[GameInput\]", RegexOptions.RightToLeft);
                Assert.True(lastWarning.Success, error);
                Assert.Contains($"重录失败（第 {lastWarning.Groups[1].Value} 帧）", error);
                Assert.Contains("ReplayRecorder.Stop", error);
                Assert.Contains("IOException", error);
                Assert.DoesNotContain("重录已取消", error);
            }
            else
            {
                Assert.Contains("重录已取消", error);
                Assert.DoesNotContain("重录失败", error);
            }
            Assert.Equal(sourceBytes, File.ReadAllBytes(source));
            Assert.Equal(sourceTime, File.GetLastWriteTimeUtc(source));
            Assert.Equal(historyBytes, File.ReadAllBytes(history));
            Assert.Equal(historyTime, File.GetLastWriteTimeUtc(history));
            Assert.Equal(afterOutput, File.Exists(output));
            if (afterOutput)
            {
                Assert.Contains(output, error);
                Assert.Contains("文件可能不完整", error);
                var rows = ReplayFile.Read(output);
                var last = rows.Last().Frame;
                Assert.InRange(last, 50, failDuringStop ? 50 : 149);
                Assert.Equal(Enumerable.Range(1, (int)last).Select(frame => (long)frame),
                    rows.Where(row => row.Kind == (byte)RecordKind.FrameEnd).Select(row => row.Frame));
                using var closed = File.Open(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            else
            {
                Assert.DoesNotContain(output, error);
                Assert.DoesNotContain("文件可能不完整", error);
            }
        }
        finally
        {
            Console.SetError(originalError);
            directory.Delete(recursive: true);
        }
    }

    private static async Task<FileStream> LockNextWrite(string output, Task command)
    {
        Assert.True(await WaitForWrittenUnit(output, command, TestContext.Current.CancellationToken));
        var blocker = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            blocker.Lock(blocker.Length, 4096);
            return blocker;
        }
        catch
        {
            blocker.Dispose();
            throw;
        }
    }

    private static async Task<bool> WaitForWrittenUnit(string output, Task command, CancellationToken stopping)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(22));
        while (!command.IsCompleted)
        {
            if (File.Exists(output) && new FileInfo(output).Length > 0) return true;
            await Task.Delay(25, timeout.Token);
        }
        return false;
    }
}
