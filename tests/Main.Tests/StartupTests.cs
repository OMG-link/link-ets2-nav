using System.Diagnostics;
using System.Text;
using System.Runtime.Versioning;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;
using Replay.Tests;
using static Main.Tests.RerecordInputTests;

namespace Main.Tests;

[CollectionDefinition(nameof(StandaloneCommands))]
public sealed class StandaloneCommands;

[Collection(nameof(StandaloneCommands))]
public sealed class StartupTests
{
    [Fact]
    public void StandaloneHostUsesTheGameAndManagementPageEndpoints()
    {
        var host = LinkEts2Nav.DriverHost.Standalone;
        Assert.Equal("LinkEts2Nav.Game", host.PipeName);
        Assert.Equal(28571, host.Port);
        Assert.Equal("LinkEts2Nav.Standalone", host.InstanceName);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LinkEts2Nav"), host.DataDirectory);
    }

    [Theory]
    [InlineData("--check", 0)]
    [InlineData("--unknown", 2)]
    public async Task ApplicationStartsOutsideTheRepository(string argument, int expectedExit)
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        try
        {
            var (exit, output, error) = await Run(directory, argument);
            Assert.True(exit == expectedExit, output + error);
            if (expectedExit == 0)
            {
                Assert.Contains("自检通过", output);
                var startup = Assert.Single(output.Split(Environment.NewLine),
                    line => line.Contains("导航会话已启动。"));
                Assert.Contains("[INF]", startup);
                Assert.Contains("[0] [Driver]", startup);
                Assert.Empty(error);
            }
            else
                Assert.Contains("--help", error);
            Assert.Empty(directory.EnumerateDirectories("LinkEts2Nav-*"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("new.log", false)]
    [InlineData("recording", false)]
    [InlineData("重录结果/路线 1.log", true)]
    [InlineData("已有目录/路线 2.txt", false)]
    [SupportedOSPlatform("windows")]
    public async Task RerecordUsesTheOutputFileNameInTheWorkingDirectory(string outputPath, bool createParent)
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        try
        {
            var source = Path.Combine(directory.FullName, "original.log");
            var session = Write(source, [Keyframe(0)]);
            var parent = Path.GetDirectoryName(outputPath);
            if (!createParent && !string.IsNullOrEmpty(parent)) directory.CreateSubdirectory(parent);
            var (exit, output, error) = await Run(directory, "--rerecord", "original.log", "--output", outputPath);
            Assert.True(exit == 0, output + error);
            Assert.Contains("第 0 帧", output);
            Assert.DoesNotContain("[Ui]", output + error);
            var target = Path.GetFullPath(outputPath, directory.FullName);
            Assert.Contains(target, output);
            var checkpoint = Assert.Single(ReplayFile.Read(target));
            Assert.Equal(1L, checkpoint.Sequence);
            Assert.Equal(0L, checkpoint.Frame);
            Assert.Equal((byte)RecordKind.Keyframe, checkpoint.Kind);
            Assert.Equal(["Driver", "GameInput", "GameDataManager"], checkpoint.Entries.Select(entry => entry.Module));
            Assert.Equal(Number(0), checkpoint.Entries[0].Data);
            var input = GameInputKeyframe.Decode(checkpoint.Entries[1].Data);
            Assert.Equal(default, input.Connection);
            Assert.Null(input.State);
            var gdm = SectorKeyframe.Decode(checkpoint.Entries[2].Data);
            Assert.Null(gdm.Source);
            Assert.Equal(Number(0)[..sizeof(int)], gdm.Coordinates.ToArray());
            Assert.NotEqual(session, checkpoint.Session);
            Assert.Equal(2, directory.EnumerateFiles("*", SearchOption.AllDirectories).Count());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task LegacyReplayPlaysFromEitherCheckpointAndRerecordsWithCurrentDriverNames()
    {
        var directory = Directory.CreateTempSubdirectory("legacy-driver-");
        try
        {
            var source = Path.Combine(directory.FullName, "legacy.log");
            Write(source,
            [
                LegacyKeyframe(0), (1, RecordKind.FrameEnd, Entries(("Main", Number(1000)))),
                LegacyKeyframe(1), (2, RecordKind.FrameEnd, Entries(("Main", Number(1200)))),
                (2, RecordKind.PluginRestart, Entries(("Main", Array.Empty<byte>())))
            ]);
            var original = File.ReadAllBytes(source);
            Assert.All(ReplayReader.Read(source), row =>
            {
                Assert.Contains("Driver", row.Entries.Keys);
                Assert.DoesNotContain("Main", row.Entries.Keys);
            });
            string[][] replayCommands = [["--replay", "legacy.log"], ["--replay", "legacy.log", "--from-frame", "1"]];
            foreach (var args in replayCommands)
            {
                var replay = await Run(directory, args);
                Assert.True(replay.Exit == 0, replay.Output + replay.Error);
            }

            var rerecord = await Run(directory, "--rerecord", "legacy.log", "--output", "current.log");
            Assert.True(rerecord.Exit == 0, rerecord.Output + rerecord.Error);
            Assert.Contains("第 2 帧", rerecord.Output);
            var rows = ReplayFile.Read(Path.Combine(directory.FullName, "current.log"));
            Assert.Equal(new byte[] { 1, 3, 3 }, rows.Select(row => row.Kind));
            Assert.All(rows, row => Assert.Equal("Driver", row.Entries[0].Module));
            Assert.DoesNotContain(rows.SelectMany(row => row.Entries), entry => entry.Module == "Main");
            Assert.Equal(original, File.ReadAllBytes(source));

            var current = await Run(directory, "--replay", "current.log");
            Assert.True(current.Exit == 0, current.Output + current.Error);
        }
        finally { directory.Delete(recursive: true); }

        static (long Frame, RecordKind Kind, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Entries) LegacyKeyframe(long frame) =>
            (frame, RecordKind.Keyframe, Entries(("Main", Number(frame)),
                ("GameInput", GameInputKeyframe.Encode(default, null, new GameLogParser())),
                ("GameDataManager", SectorKeyframe.Encode(null, new byte[sizeof(int)]))));
    }

    [Fact]
    public async Task RerecordHelpAndArgumentErrors()
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        try
        {
            directory.CreateSubdirectory("existing");
            var help = await Run(directory, "--help");
            Assert.Equal(0, help.Exit);
            Assert.Contains("--rerecord <原回放文件> --output <输出文件>", help.Output);
            string[][] invalid =
            [
                ["--rerecord"], ["--rerecord", "", "--output", "file"], ["--rerecord", "old", "--output", " "],
                ["--rerecord", "old", "--output", "new", "--check"], ["--rerecord", "--replay", "--output", "new"],
                ["--rerecord", "old", "--output", "--from-frame"], ["--check", "--rerecord", "old", "--output", "new"]
            ];
            foreach (var arguments in invalid)
            {
                var result = await Run(directory, arguments);
                Assert.Equal(2, result.Exit);
                Assert.Contains("--help", result.Error);
            }

            foreach (var path in new[] { "existing", "missing/" })
            {
                var result = await Run(directory, "--rerecord", "old", "--output", path);
                Assert.Equal(2, result.Exit);
                Assert.Contains("需要提供文件名", result.Error);
            }
            Assert.Empty(directory.EnumerateFiles("*", SearchOption.AllDirectories));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("input")]
    [InlineData("late checkpoint")]
    [InlineData("missing Main")]
    [InlineData("wrong frame")]
    [SupportedOSPlatform("windows")]
    public async Task InvalidStartDoesNotCreateAnOutputOrItsParent(string fault)
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.log");
            Write(source, fault switch
            {
                "empty" => [],
                "input" => [(0, RecordKind.Input, Entries(("GameInput", new byte[] { 7 })))],
                "late checkpoint" => [Keyframe(50)],
                "missing Main" => [(0, RecordKind.Keyframe, Entries(("GameInput", new byte[] { 5 })))],
                _ => [(0, RecordKind.Keyframe, Entries(("Main", Number(1))))]
            });
            var result = await Run(directory, "--rerecord", "source.log", "--output", "new/out.log");
            Assert.Equal(1, result.Exit);
            Assert.Contains("第 0 帧", result.Error);
            if (fault == "late checkpoint") Assert.Contains("第 50 帧", result.Error);
            if (fault == "input")
                Assert.Contains("应为第 0 帧全局关键帧", result.Error);
            Assert.DoesNotContain("已保留", result.Error);
            Assert.False(Directory.Exists(Path.Combine(directory.FullName, "new")));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ExistingFilesAndAnUnusableParentStayUntouched()
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.log");
            Write(source, [Keyframe(0)]);
            var existing = Path.Combine(directory.FullName, "existing");
            File.WriteAllText(existing, "original");
            var original = File.ReadAllBytes(source);
            var originalTime = File.GetLastWriteTimeUtc(source);
            var existingTime = File.GetLastWriteTimeUtc(existing);

            foreach (var output in new[] { "source.log", "existing", "existing/out.log" })
            {
                var result = await Run(directory, "--rerecord", "source.log", "--output", output);
                Assert.Equal(1, result.Exit);
                Assert.Contains("重录失败", result.Error);
                Assert.DoesNotContain("已保留", result.Error);
                Assert.Equal(original, File.ReadAllBytes(source));
                Assert.Equal(originalTime, File.GetLastWriteTimeUtc(source));
                Assert.Equal("original", File.ReadAllText(existing));
                Assert.Equal(existingTime, File.GetLastWriteTimeUtc(existing));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("--replay", false)]
    [InlineData("--replay", true)]
    [InlineData("--rerecord", false)]
    [InlineData("--rerecord", true)]
    [SupportedOSPlatform("windows")]
    public async Task ReportsTheFailedFrameAndOriginalStack(string command, bool duringFrame)
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        try
        {
            var checkpoint = Entries(("Main", Number(0)),
                ("GameInput", GameInputKeyframe.Encode(default, null, new GameLogParser())),
                ("GameDataManager", SectorKeyframe.Encode(null, new byte[sizeof(int)])));
            // An unknown version fails at injection. A disconnect before connecting fails at synchronization.
            byte[] input = duringFrame ? GameReplayData.EncodeFrame([new(GamePipeInputKind.Disconnected)], []) : [255];
            Write(Path.Combine(directory.FullName, "source.log"),
                [(0, RecordKind.Keyframe, checkpoint), End(1), (2, RecordKind.Input, Entries(("GameInput", input))), End(2)]);

            var result = command == "--replay"
                ? await Run(directory, command, "source.log")
                : await Run(directory, command, "source.log", "--output", "output.log");

            Assert.Equal(1, result.Exit);
            Assert.Contains("第 2 帧", result.Error);
            Assert.DoesNotContain("第 1 帧", result.Error);
            Assert.Contains(nameof(InvalidDataException), result.Error);
            Assert.Contains(duringFrame ? nameof(GameInputSession.SynchronizeFrame) : nameof(GameReplayData.DecodeFrame), result.Error);
            if (command == "--rerecord")
            {
                var output = Path.Combine(directory.FullName, "output.log");
                Assert.Contains("重录失败", result.Error);
                Assert.DoesNotContain("重录结束", result.Output);
                Assert.Contains("文件可能不完整", result.Error);
                Assert.Contains(output, result.Error);
                Assert.Equal(1, ReplayFile.Read(output).Last().Frame);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task CorruptEntryReportsItsFrameAndRetainsOnlyTheCompletedPrefix()
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.log");
            Write(source, [Keyframe(0), End(1), (2, RecordKind.Input, Entries(("GameInput", new byte[] { 7 })))]);
            var bytes = File.ReadAllBytes(source);
            var size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 4));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(bytes.Length - size + 49), 999);
            File.WriteAllBytes(source, bytes);
            var result = await Run(directory, "--rerecord", "source.log", "--output", "new.log");
            Assert.Equal(1, result.Exit);
            Assert.Contains("第 2 帧", result.Error);
            Assert.Contains("数据长度无效", result.Error);
            Assert.Contains("文件可能不完整", result.Error);
            Assert.Equal(1, ReplayFile.Read(Path.Combine(directory.FullName, "new.log")).Last().Frame);
            Assert.Equal(bytes, File.ReadAllBytes(source));
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static async Task<(int Exit, string Output, string Error)> Run(DirectoryInfo directory, params string[] arguments)
    {
        var isolate = arguments is not (["--check"] or ["--help"] or ["--unknown"]);
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { isolate ? typeof(TestHost).Assembly.Location : Path.Combine(AppContext.BaseDirectory, "LinkEts2Nav.dll") },
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = directory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (isolate) start.ArgumentList.Add("--isolated-command");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["TEMP"] = start.Environment["TMP"] = start.Environment["TMPDIR"] = directory.FullName;
        using var child = Process.Start(start)!;
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await child.WaitForExitAsync(timeout.Token);
            return (child.ExitCode, await stdout, await stderr);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
