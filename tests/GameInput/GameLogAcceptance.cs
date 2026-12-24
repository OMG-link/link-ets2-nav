using System.Text;
using LinkEts2Nav.Input;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace LinkEts2Nav.Tests;

internal static class GameLogAcceptance
{
    private const string Save = "Loading save. Type: 0, slot: 0, path: /home/profiles/test/save/autosave/game.sii";
    private const string InitialSave = "Loading game state from initial save";
    private const string Timestamp = "00:10:17.557 : ";
    private const string FirstMod = "mods/workshop/10/latest";
    private const string SecondMod = "mods/workshop/20/universal.zip";
    private const string LocalMod = "mods/local/mod-local.scs";

    internal static void Run()
    {
        CommunicationStatusAndReconnect();
        RestoreAndRebuild();
        ReadIncrementally();
        InitializationWhileLocked();
        InitialHistoryResumesAfterLockedBlock();
        OpenOrCompareWhileLocked();
        LaterBlockWhileLocked();
        ActiveModRounds();
        MapAndArchiveRounds();
        OfficialMapReadiness();
        EquivalentLogPrefixes(mapFirst: true);
        EquivalentLogPrefixes(mapFirst: false);
        MapAfterReload(switchedMap: false);
        MapAfterReload(switchedMap: true);
        Console.WriteLine("Game log and session acceptance passed.");
    }

    private static void CommunicationStatusAndReconnect()
    {
        using var log = new LogFixture();
        log.AppendLines("Game log initialized.");
        using var pipe = new GamePipeSession();
        var session = pipe.Session;
        using var saves = session.SaveLoads.Subscribe();
        using var reconnects = session.Reconnects.Subscribe();
        using var saveReceipt = session.SubscribeSaveLoads();
        using var reconnectReceipt = session.SubscribeReconnects();

        Check.Equal(false, session.GetGameAvailability());
        Synchronize(everConnected: false, connected: false, available: false);
        pipe.Connect();
        Synchronize(everConnected: true, connected: true, available: false);
        Check.Equal(0, session.Reconnects.ReadNew(reconnects).Count);
        pipe.Enqueue(GameSample.Full(userDirectory: log.DirectoryPath));
        Synchronize(everConnected: true, connected: true, available: true);
        Check.Equal(false, saveReceipt.ReadNew());
        Check.Equal(false, reconnectReceipt.ReadNew());
        var frame = Frame(session);
        Check.Equal(true, frame.Telemetry.Paused);
        Check.Equal(false, frame.Telemetry.Placement.Known);
        Check.Equal(default(GameLogConfiguration), frame.ProfileConfiguration);
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);

        using var disconnected = new ManualResetEventSlim();
        ReceiverObservations.Disconnected = disconnected.Set;
        pipe.ClosePipe();
        Check.Wait(disconnected);
        log.AppendLines(Save);
        Synchronize(everConnected: true, connected: false, available: false);
        Check.Equal(true, saveReceipt.ReadNew());
        Check.Equal(false, saveReceipt.ReadNew());
        Check.Equal(false, reconnectReceipt.ReadNew());
        Check.Equal(Save, session.SaveLoads.ReadNew(saves).Single().Text);
        Check.Equal(0, session.Reconnects.ReadNew(reconnects).Count);

        pipe.Connect();
        Synchronize(everConnected: true, connected: true, available: false);
        Check.Equal(false, saveReceipt.ReadNew());
        Check.Equal(true, reconnectReceipt.ReadNew());
        Check.Equal(false, reconnectReceipt.ReadNew());
        Check.Equal(1, session.Reconnects.ReadNew(reconnects).Count);
        session.SynchronizeFrame();
        Check.Equal(0, session.Reconnects.ReadNew(reconnects).Count);
        pipe.Enqueue(GameSample.Full(userDirectory: log.DirectoryPath));
        Synchronize(everConnected: true, connected: true, available: true);
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        Check.Equal(0, session.Reconnects.ReadNew(reconnects).Count);
        ReceiverObservations.Disconnected = null;

        void Synchronize(bool everConnected, bool connected, bool available)
        {
            session.SynchronizeFrame();
            Check.Equal(available, session.GetGameAvailability());
            Check.Equal(available, session.IsGameAvailable);
            Check.Equal(available, session.Frame is not null);
            Check.Equal(new GameConnection(everConnected, connected), session.FrameSnapshot.Connection);
        }
    }

    private static void RestoreAndRebuild()
    {
        using var log = new LogFixture();
        log.AppendLines("Euro Truck Simulator 2 init ver.1.62.4.2s (rev. 25ba9cb527ff)");
        log.AppendLines(MapRound("/map/previous.mbd", "/map/extra"));
        log.AppendLines(ModsRound(FirstMod, SecondMod, LocalMod));
        log.AppendLines(Save);
        log.AppendLines(MapRound("/map/europe.mbd"));
        log.AppendLines("[mods] Active 0 mods (local: 0, workshop: 0)", InitialSave);

        using (var pipe = new GamePipeSession())
        {
            var session = pipe.Session;
            using var saves = session.SaveLoads.Subscribe();
            using var reconnects = session.Reconnects.Subscribe();
            ConnectWithLog(pipe, log);
            AssertRestored(Frame(session));
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
            Check.Equal(0, session.Reconnects.ReadNew(reconnects).Count);

            log.AppendLines(Save);
            session.SynchronizeFrame();
            Check.Equal(Save, session.SaveLoads.ReadNew(saves).Single().Text);
            session.SynchronizeFrame();
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
            AssertRestored(Frame(session));
        }

        using (var pipe = new GamePipeSession())
        {
            var session = pipe.Session;
            using var saves = session.SaveLoads.Subscribe();
            using var reconnects = session.Reconnects.Subscribe();
            pipe.Connect();
            pipe.Enqueue(GameSample.Full(userDirectory: log.DirectoryPath));
            // These bytes arrive after the first full message but before the first plugin frame.
            log.AppendLines(InitialSave);
            session.SynchronizeFrame();
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
            for (var i = 0; i < 3; i++)
            {
                session.SynchronizeFrame();
                AssertRestored(Frame(session));
                Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
                Check.Equal(0, session.Reconnects.ReadNew(reconnects).Count);
            }
            log.AppendLines(Save);
            session.SynchronizeFrame();
            Check.Equal(Save, session.SaveLoads.ReadNew(saves).Single().Text);
        }

        static void AssertRestored(GameInputFrame frame)
        {
            Check.Equal("eut2", frame.Game!.Id);
            Check.Equal("1.62.4.3", frame.Game.Version);
            var config = frame.ProfileConfiguration;
            Check.Equal(new Reported<string?>(true, "25ba9cb527ff"), config.BuildRevision);
            Check.Equal("/map/europe.mbd", Check.Present(config.Map.Value).Path);
            Check.Equal(0, Check.Present(config.Map.Value).ExtraSectorSources.Count);
            Check.Equal(0, Check.Present(config.Mods.Value).ActiveCount);
            Check.Equal(0, Check.Present(config.Mods.Value).Paths.Count);
        }
    }

    private static void ReadIncrementally()
    {
        using var log = new LogFixture();
        using var pipe = new GamePipeSession();
        var session = pipe.Session;
        using var saves = session.SaveLoads.Subscribe();

        log.AppendLines("Euro Truck Simulator 2 init ver.1.62.4.2s (rev. old-revision)");
        log.AppendText(Timestamp + "Loading game state ");
        ConnectWithLog(pipe, log);
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        var original = Frame(session).ProfileConfiguration;
        Check.Equal("old-revision", original.BuildRevision.Value);

        log.AppendText("from initial save\r");
        session.SynchronizeFrame();
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        log.AppendText("\n");
        session.SynchronizeFrame();
        Check.Equal(InitialSave, session.SaveLoads.ReadNew(saves).Single().Text);

        const string unicodeSave = "Loading save. Path: /home/\u5B58\u6863";
        var bytes = Encoding.UTF8.GetBytes(Timestamp + unicodeSave + "\r\n");
        var split = Array.IndexOf(bytes, (byte)0xE5) + 1;
        log.AppendBytes(bytes.AsSpan(0, split));
        session.SynchronizeFrame();
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        log.AppendBytes(bytes.AsSpan(split));
        session.SynchronizeFrame();
        Check.Equal(unicodeSave, session.SaveLoads.ReadNew(saves).Single().Text);

        log.AppendLines(Save, Save, "Loading game state from initial save (extra text)", "Other: " + Save);
        session.SynchronizeFrame();
        Check.Sequence(new[] { Save, Save }, session.SaveLoads.ReadNew(saves).Select(item => item.Text));
        session.SynchronizeFrame();
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);

        log.AppendText(Timestamp + "Loading save.");
        session.SynchronizeFrame();
        log.TruncateTo(Timestamp + InitialSave + "\r\n");
        session.SynchronizeFrame();
        Check.Equal(InitialSave, session.SaveLoads.ReadNew(saves).Single().Text);
        Check.Equal(default(GameLogConfiguration), Frame(session).ProfileConfiguration);
        Check.Equal(true, session.IsGameAvailable);
        Check.Equal("old-revision", original.BuildRevision.Value);

        log.AppendLines(MapRound("/map/before-replace.mbd", "/map/extra"));
        session.SynchronizeFrame();
        Check.Equal("/map/before-replace.mbd", Frame(session).ProfileConfiguration.Map.Value!.Path);
        log.ReplaceWith(Timestamp + Save + "\r\n" + new string(' ', 512));
        session.SynchronizeFrame();
        Check.Equal(Save, session.SaveLoads.ReadNew(saves).Single().Text);
        Check.Equal(default(GameLogConfiguration), Frame(session).ProfileConfiguration);
        Check.Equal(true, session.IsGameAvailable);
        var rewritten = Timestamp + InitialSave + "\r\n" + new string(' ', 768);
        log.TruncateTo(rewritten);
        session.SynchronizeFrame();
        Check.Equal(InitialSave, session.SaveLoads.ReadNew(saves).Single().Text);
        log.ReplaceWith(rewritten);
        session.SynchronizeFrame();
        Check.Equal(InitialSave, session.SaveLoads.ReadNew(saves).Single().Text);
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
    }

    private static void InitializationWhileLocked()
    {
        const string revision = "historical";
        using var log = new LogFixture();
        log.AppendLines(BuildRevision(revision), Save);
        using var pipe = new GamePipeSession();
        var session = pipe.Session;
        using var saves = session.SaveLoads.Subscribe();

        using (var writer = log.OpenWriter())
        {
            writer.Lock(0, 1);
            ConnectWithLog(pipe, log);
            AssertLockedFrame(pipe, expectedRevision: null);
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);

            LogFixture.AppendText(writer, LogFixture.Lines(InitialSave));
            session.SynchronizeFrame();
            AssertLockedFrame(pipe, expectedRevision: null);
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        }

        session.SynchronizeFrame();
        AssertLockedFrame(pipe, revision);
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        log.AppendLines(InitialSave);
        session.SynchronizeFrame();
        Check.Equal(InitialSave, session.SaveLoads.ReadNew(saves).Single().Text);
        session.SynchronizeFrame();
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
    }

    private static void InitialHistoryResumesAfterLockedBlock()
    {
        using var log = new LogFixture();
        var batches = new List<IReadOnlyList<GameLogInput>>();
        var recorder = new TestReplayAppender((_, data) => batches.Add(GameReplayData.DecodeFrame(data.ToArray()).Log));
        using var pipe = new GamePipeSession(recorder);
        var input = pipe.Session;
        using var saves = input.SaveLoads.Subscribe();
        var revision = Timestamp + BuildRevision("first-block");
        var padding = new string(' ', GameLogTail.ReadBlockSize - revision.Length - 4);
        log.AppendText(revision + "\r\n" + padding + "\r\n" + LogFixture.Lines(Save));
        using (var writer = log.OpenWriter())
        {
            writer.Lock(GameLogTail.ReadBlockSize, 1);
            ConnectWithLog(pipe, log);
            AssertLockedFrame(pipe, "first-block");
            Check.Equal(0, input.SaveLoads.ReadNew(saves).Count);
            Check.Sequence(new GameLogInput[] { new(GameLogInputKind.History, revision), new(GameLogInputKind.History, padding) },
                batches.Single());
            LogFixture.AppendText(writer, LogFixture.Lines(InitialSave));
        }
        input.SynchronizeFrame();
        Check.Equal(2, batches.Count);
        Check.Sequence(new GameLogInput[]
        {
            new(GameLogInputKind.History, Timestamp + Save),
            new(GameLogInputKind.NewLine, Timestamp + InitialSave)
        }, batches[1]);
        Check.Equal(InitialSave, input.SaveLoads.ReadNew(saves).Single().Text);
        input.SynchronizeFrame();
        Check.Equal(2, batches.Count);
        Check.Equal(0, input.SaveLoads.ReadNew(saves).Count);
    }

    private static void OpenOrCompareWhileLocked()
    {
        const string revision = "original";
        using var log = new LogFixture();
        log.AppendLines(BuildRevision(revision));
        using var pipe = new GamePipeSession();
        var session = pipe.Session;
        using var saves = session.SaveLoads.Subscribe();
        ConnectWithLog(pipe, log);
        AssertLockedFrame(pipe, revision);

        using (var writer = log.OpenWriter(FileShare.None))
        {
            LogFixture.AppendText(writer, LogFixture.Lines(InitialSave));
            session.SynchronizeFrame();
            AssertLockedFrame(pipe, revision);
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        }
        session.SynchronizeFrame();
        Check.Equal(InitialSave, session.SaveLoads.ReadNew(saves).Single().Text);

        using (var writer = log.OpenWriter())
        {
            writer.Lock(0, 1);
            LogFixture.AppendText(writer, LogFixture.Lines(Save));
            session.SynchronizeFrame();
            AssertLockedFrame(pipe, revision);
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        }
        session.SynchronizeFrame();
        AssertLockedFrame(pipe, revision);
        Check.Equal(Save, session.SaveLoads.ReadNew(saves).Single().Text);
        session.SynchronizeFrame();
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
    }

    private static void LaterBlockWhileLocked()
    {
        const string revision = "updated";
        using var log = new LogFixture();
        log.AppendLines(BuildRevision("original"));
        using var pipe = new GamePipeSession();
        var session = pipe.Session;
        using var saves = session.SaveLoads.Subscribe();
        ConnectWithLog(pipe, log);
        AssertLockedFrame(pipe, "original");

        const string eventA = "Loading save. A";
        const string eventB = "Loading game state from initial save";
        const int split = 18;
        var first = LogFixture.Lines([BuildRevision(revision), eventA, Mount("install/def.scs"), Summary("scs", 1),
            .. MapRound("/map/europe.mbd")]);
        var partial = Timestamp + eventB[..split];
        first += new string(' ', GameLogTail.ReadBlockSize - first.Length - 2 - partial.Length) + "\r\n" + partial;
        var second = eventB[split..] + "\r\n";
        second += new string(' ', GameLogTail.ReadBlockSize - second.Length - 2) + "\r\n";
        Check.Equal(GameLogTail.ReadBlockSize, Encoding.UTF8.GetByteCount(first));
        Check.Equal(GameLogTail.ReadBlockSize, Encoding.UTF8.GetByteCount(second));

        using (var writer = log.OpenWriter())
        {
            var start = writer.Length;
            LogFixture.AppendText(writer, first + second);
            writer.Lock(start + GameLogTail.ReadBlockSize, GameLogTail.ReadBlockSize);

            session.SynchronizeFrame();
            AssertLockedFrame(pipe, revision);
            AssertSource(session.GetOfficialMapSource(), "/map/europe.mbd", [], ["install/def.scs"]);
            Check.Equal(eventA, session.SaveLoads.ReadNew(saves).Single().Text);

            session.SynchronizeFrame();
            AssertLockedFrame(pipe, revision);
            Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
        }

        session.SynchronizeFrame();
        AssertLockedFrame(pipe, revision);
        AssertSource(session.GetOfficialMapSource(), "/map/europe.mbd", [], ["install/def.scs"]);
        Check.Equal(eventB, session.SaveLoads.ReadNew(saves).Single().Text);
        using (var writer = log.OpenWriter())
        {
            var start = writer.Length;
            LogFixture.AppendText(writer, Timestamp + "Map '/map/other.mbd' loading started ....");
            writer.Lock(start, writer.Length - start);
            session.SynchronizeFrame();
            AssertSource(session.GetOfficialMapSource(), "/map/europe.mbd", [], ["install/def.scs"]);
        }
        session.SynchronizeFrame();
        AssertSource(session.GetOfficialMapSource(), "/map/europe.mbd", [], ["install/def.scs"]);
        Check.Equal(0, session.SaveLoads.ReadNew(saves).Count);
    }

    private static void AssertLockedFrame(GamePipeSession pipe, string? expectedRevision)
    {
        Check.Equal(true, pipe.Session.IsGameAvailable);
        Check.Equal(expectedRevision, Frame(pipe.Session).ProfileConfiguration.BuildRevision.Value);
        Check.Equal(0, pipe.ReportCount);
    }

    private static string BuildRevision(string revision) =>
        $"Euro Truck Simulator 2 init ver.1.62.4.2s (rev. {revision})";

    private static void ActiveModRounds()
    {
        using var log = new LogFixture();
        var rounds = new[]
        {
            new[] { FirstMod, "mods/local/latest.scs", SecondMod },
            new[] { "mods/local/universal.scs", SecondMod, FirstMod },
            new[] { SecondMod, FirstMod, "mods/local/Map, signs.scs" },
            new[] { "mods/local/road_v1,62.scs", FirstMod, SecondMod }
        };
        using (var pipe = new GamePipeSession())
        {
            var session = pipe.Session;
            log.AppendLines(PreviewMounts());
            ConnectWithLog(pipe, log);
            Check.Equal(false, Frame(session).ProfileConfiguration.Mods.Known);
            foreach (var round in rounds)
            {
                log.AppendLines(ModsRound(round));
                log.AppendLines(PreviewMounts());
                session.SynchronizeFrame();
                AssertMods(Frame(session), 3, round);
            }
        }

        using (var pipe = new GamePipeSession())
        {
            var session = pipe.Session;
            ConnectWithLog(pipe, log);
            var restored = AssertMods(Frame(session), 3, rounds[^1]);

            log.AppendLines("[mods] Active 0 mods (local: 0, workshop: 0)", "[ufs] mod pool: 0 packs, 0 files, 0 dirs");
            log.AppendLines(PreviewMounts());
            session.SynchronizeFrame();
            AssertMods(Frame(session), 0);
            Check.Sequence(rounds[^1], restored.Paths);
            Check.Reject<NotSupportedException>(() => ((IList<string>)restored.Paths).Clear());
        }

        using (var pipe = new GamePipeSession())
        {
            ConnectWithLog(pipe, log);
            AssertMods(Frame(pipe.Session), 0);
        }
    }


    private static void MapAndArchiveRounds()
    {
        using var log = new LogFixture();
        using var pipe = new GamePipeSession();
        const string core = "install with spaces/core.scs";
        const string baseMap = "install with spaces/base_map.scs";
        const string def = "install with spaces/def.scs";
        const string east = "install with spaces/dlc_east.scs";
        const string west = "install with spaces/dlc_west.scs";
        const string north = "install with spaces/dlc_north.scs";
        var session = pipe.Session;
        log.AppendLines(Validate("core.scs", "CoRE"), Mount(core, "core"),
            Validate("base_map.scs", "MaP"), Mount(baseMap), Validate("def.scs", "DeF-1"), Mount(def),
            Summary("core", 1), Summary("scs", 2), Validate("dlc_east.scs", "EaST"),
            Validate("dlc_west.scs", "WeST"), Validate("dlc_north.scs", "NoRTH"), Mount(east), Summary("scs", 3));
        log.AppendLines(ModsRound(FirstMod, SecondMod, LocalMod));
        log.AppendLines(MapRound("/map/europe.mbd", "/map/event2023"));
        ConnectWithLog(pipe, log);

        var first = Frame(session);
        AssertSource(session.GetOfficialMapSource(), "/map/europe.mbd", ["/map/event2023"], [core, baseMap, def, east]);
        AssertMap(first, "/map/event2023");
        AssertArchives(first, ("core", "core.scs", "CoRE", core), ("scs", "base_map.scs", "MaP", baseMap),
            ("scs", "def.scs", "DeF-1", def), ("scs", "dlc_east.scs", "EaST", east));

        log.AppendLines(Validate("def.scs", "DeF-2"), Mount(def), Summary("scs", 3));
        session.SynchronizeFrame();
        var changedDef = Frame(session);
        AssertMap(changedDef, "/map/event2023");
        AssertArchives(changedDef, ("core", "core.scs", "CoRE", core), ("scs", "base_map.scs", "MaP", baseMap),
            ("scs", "dlc_east.scs", "EaST", east), ("scs", "def.scs", "DeF-2", def));

        log.AppendLines(Mount(east), Mount(west), Mount(north), Summary("scs", 5));
        session.SynchronizeFrame();
        AssertArchives(Frame(session), ("core", "core.scs", "CoRE", core), ("scs", "base_map.scs", "MaP", baseMap),
            ("scs", "def.scs", "DeF-2", def), ("scs", "dlc_east.scs", "EaST", east),
            ("scs", "dlc_west.scs", "WeST", west), ("scs", "dlc_north.scs", "NoRTH", north));

        log.AppendLines(Mount(north), Mount(east), Summary("scs", 4));
        log.AppendLines(MapRound("/map/europe.mbd", "/map/event2023", "/map/extra"));
        session.SynchronizeFrame();
        var changedMap = Frame(session);
        AssertSource(session.GetOfficialMapSource(), "/map/europe.mbd", ["/map/event2023", "/map/extra"],
            [core, baseMap, def, north, east]);
        AssertMap(changedMap, "/map/event2023", "/map/extra");
        AssertArchives(changedMap, ("core", "core.scs", "CoRE", core), ("scs", "base_map.scs", "MaP", baseMap),
            ("scs", "def.scs", "DeF-2", def), ("scs", "dlc_north.scs", "NoRTH", north), ("scs", "dlc_east.scs", "EaST", east));

        log.AppendLines(Summary("scs", 2));
        log.AppendLines(MapRound("/map/europe.mbd"));
        log.AppendLines(ModsRound(SecondMod, FirstMod, LocalMod));
        session.SynchronizeFrame();
        var last = Frame(session);
        AssertSource(session.GetOfficialMapSource(), "/map/europe.mbd", [], [core, baseMap, def]);
        AssertArchives(last, ("core", "core.scs", "CoRE", core), ("scs", "base_map.scs", "MaP", baseMap),
            ("scs", "def.scs", "DeF-2", def));
        AssertMap(last);
        AssertMods(last, 3, SecondMod, FirstMod, LocalMod);
        AssertMap(first, "/map/event2023");
        AssertMods(first, 3, FirstMod, SecondMod, LocalMod);
        Check.Equal("DeF-1", first.ProfileConfiguration.OfficialArchives.Value![2].ValidationId.Value);
        Check.Reject<NotSupportedException>(() =>
            ((IList<GameLogArchive>)first.ProfileConfiguration.OfficialArchives.Value!).Clear());
        Check.Reject<NotSupportedException>(() =>
            ((IList<string>)changedMap.ProfileConfiguration.Map.Value!.ExtraSectorSources).Clear());
    }

    private static void OfficialMapReadiness()
    {
        const string map = "/map/europe.mbd";
        const string first = "install/def.scs";
        const string second = "install/base.scs";
        const string third = "install/base_map.scs";
        const string core = "install/core.scs";
        const string replacement = "replacement/DEF.scs";
        using var log = new LogFixture();
        using var pipe = new GamePipeSession();
        var session = pipe.Session;
        using var saves = session.SubscribeSaveLoads();
        ConnectWithLog(pipe, log);

        Update("Map loaded");
        Check.Equal(null, session.GetOfficialMapSource());
        Update(MapRound(map));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Summary("dlc", 0));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Mount(first), Mount(core, "core"), Summary("core", 1));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Mount(second), Summary("scs", 3));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Mount(third));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Summary("scs", 3), Summary("dlc", 0));
        var old = session.GetOfficialMapSource();
        AssertSource(old, map, [], [first, core, second, third]);

        Update(Mount(replacement), Mount(LocalMod, "mod"), Validate("def.scs", "id"));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Summary("scs", 3), Summary("dlc", 1));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Mount("install/extra.scs"));
        Update(Summary("scs", 3));
        // Four mounts retained in scs and none in dlc. The reported sum still matches.
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Summary("dlc", 0));
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Summary("scs", 4));
        var archives = new[] { core, second, third, replacement, "install/extra.scs" };
        AssertSource(session.GetOfficialMapSource(), map, [], archives);
        AssertSource(old, map, [], [first, core, second, third]);
        Check.Reject<NotSupportedException>(() => ((IList<string>)old!.Value.OfficialArchivePaths).Clear());

        Update("Map loaded", Save);
        AssertSource(session.GetOfficialMapSource(), map, [], archives);
        AssertSource(session.GetOfficialMapSource(), map, [], archives);
        Check.Equal(true, session.GetGameAvailability());
        Check.Equal(true, saves.ReadNew());
        Check.Equal(false, saves.ReadNew());

        var round = MapRound(map, "/map/extra", "/map/second");
        foreach (var line in round[..^1])
        {
            Update(line);
            Check.Equal(null, session.GetOfficialMapSource());
        }
        Update(round[^1]);
        var withExtra = session.GetOfficialMapSource();
        AssertSource(withExtra, map, ["/map/extra", "/map/second"], archives);
        Check.Reject<NotSupportedException>(() => ((IList<string>)withExtra!.Value.ExtraSectorSources).Clear());
        Update([.. MapRound(map), round[0]]);
        Check.Equal(null, session.GetOfficialMapSource());
        Update("Map loaded");
        AssertSource(session.GetOfficialMapSource(), map, [], archives);
        AssertSource(withExtra, map, ["/map/extra", "/map/second"], archives);

        log.ReplaceWith(LogFixture.Lines(MapRound(map)));
        session.SynchronizeFrame();
        Check.Equal(null, session.GetOfficialMapSource());
        Update(Mount(first), Summary("scs", 1));
        using var disconnected = new ManualResetEventSlim();
        ReceiverObservations.Disconnected = disconnected.Set;
        pipe.ClosePipe();
        Check.Wait(disconnected);
        AssertSource(session.GetOfficialMapSource(), map, [], [first]);
        session.SynchronizeFrame();
        Check.Equal(null, session.GetOfficialMapSource());

        void Update(params string[] lines)
        {
            log.AppendLines(lines);
            session.SynchronizeFrame();
        }
    }

    private static void EquivalentLogPrefixes(bool mapFirst)
    {
        const string map = "/map/europe.mbd";
        const string archive = "install/def.scs";
        var maps = MapRound(map, "/map/extra");
        var mounts = new[] { Mount(archive), Summary("scs", 1) };
        string[] lines = mapFirst ? [.. maps, .. mounts] : [.. mounts, .. maps];
        var prefixes = new List<MapSource?>();
        using (var log = new LogFixture())
        using (var pipe = new GamePipeSession())
        {
            ConnectWithLog(pipe, log);
            prefixes.Add(pipe.Session.GetOfficialMapSource());
            foreach (var line in lines)
            {
                log.AppendLines(line);
                pipe.Session.SynchronizeFrame();
                prefixes.Add(pipe.Session.GetOfficialMapSource());
            }
        }

        for (var count = 0; count <= lines.Length; count++)
        {
            VerifyPrefix(history: count, count);
            VerifyPrefix(history: count / 2, count);
        }
        foreach (var prefix in prefixes.Take(lines.Length))
            Check.Equal(null, prefix);
        AssertSource(prefixes[^1], map, ["/map/extra"], [archive]);

        void VerifyPrefix(int history, int count)
        {
            using var log = new LogFixture();
            using var pipe = new GamePipeSession();
            log.AppendLines(lines[..history]);
            ConnectWithLog(pipe, log);
            log.AppendLines(lines[history..count]);
            pipe.Session.SynchronizeFrame();
            var actual = pipe.Session.GetOfficialMapSource();
            if (prefixes[count] is { } expected)
                AssertSource(actual, expected.MapPath, expected.ExtraSectorSources, expected.OfficialArchivePaths);
            else
                Check.Equal(null, actual);
        }
    }

    private static void MapAfterReload(bool switchedMap)
    {
        const string before = "/map/europe.mbd";
        const string archive = "install/def.scs";
        var after = switchedMap ? "/map/other.mbd" : before;
        using var log = new LogFixture();
        log.AppendLines([Mount(archive), Summary("scs", 1), .. MapRound(before)]);
        using (var pipe = new GamePipeSession())
        {
            ConnectWithLog(pipe, log);
            using var saves = pipe.Session.SubscribeSaveLoads();
            if (switchedMap)
                log.AppendLines(MapRound(after));
            log.AppendLines(Save);
            pipe.Session.SynchronizeFrame();
            Check.Equal(true, saves.ReadNew());
            Check.Equal(false, saves.ReadNew());
        }
        using (var pipe = new GamePipeSession())
        {
            using var saves = pipe.Session.SubscribeSaveLoads();
            ConnectWithLog(pipe, log);
            AssertSource(pipe.Session.GetOfficialMapSource(), after, [], [archive]);
            Check.Equal(false, saves.ReadNew());
        }
    }

    internal static void AssertSource(MapSource? source, string map, IReadOnlyList<string> extras,
        IReadOnlyList<string> archives)
    {
        Check.Equal(true, source.HasValue);
        var actual = source.GetValueOrDefault();
        Check.Equal(map, actual.MapPath);
        Check.Sequence(extras, actual.ExtraSectorSources);
        Check.Sequence(archives, actual.OfficialArchivePaths);
    }

    private static void AssertMap(GameInputFrame frame, params string[] extras)
    {
        Check.Equal(true, frame.ProfileConfiguration.Map.Known);
        var map = Check.Present(frame.ProfileConfiguration.Map.Value);
        Check.Equal("/map/europe.mbd", map.Path);
        Check.Sequence(extras, map.ExtraSectorSources);
    }

    private static GameLogMods AssertMods(GameInputFrame frame, int count, params string[] paths)
    {
        Check.Equal(true, frame.ProfileConfiguration.Mods.Known);
        var mods = Check.Present(frame.ProfileConfiguration.Mods.Value);
        Check.Equal(count, mods.ActiveCount);
        Check.Sequence(paths, mods.Paths);
        return mods;
    }

    private static void AssertArchives(GameInputFrame frame, params (string Pool, string Name, string Id, string Path)[] expected)
    {
        Check.Equal(true, frame.ProfileConfiguration.OfficialArchives.Known);
        var archives = Check.Present(frame.ProfileConfiguration.OfficialArchives.Value);
        Check.Sequence(expected.Select(entry => new GameLogArchive(entry.Pool, entry.Name, new(true, entry.Id), entry.Path)),
            archives);
    }

    private static GameInputFrame Frame(GameInputSession session) => Check.Present(session.Frame);

    private static void ConnectWithLog(GamePipeSession pipe, LogFixture log)
    {
        pipe.Connect();
        pipe.Enqueue(GameSample.Full(userDirectory: log.DirectoryPath));
        pipe.Session.SynchronizeFrame();
    }

    private static string[] MapRound(string map, params string[] extras) =>
        [$"Map '{map}' loading started ....", .. extras.Select(extra => "Loading external map sectors from: " + extra), "Map loaded"];

    private static string[] ModsRound(params string[] paths) =>
        ["[mods] Active 3 mods (local: 1, workshop: 2)",
            "[mods] Active workshop mod ID 10 (name: First, version: 1.0, author: )",
            "[mods] Active workshop mod ID 20 (name: Second, version: 1.0, author: )",
            "[mods] Active local mod reported, package (name: Local, version: , author: )",
            .. paths.Select(path => Mount(path, "mod")),
            "game"];

    private static string[] PreviewMounts() =>
        [Mount("mods/workshop/99/preview.zip", "mod"), ConfirmMod("mod_workshop_package.0000000000000063")];

    private static string ConfirmMod(string package) =>
        $"[mod_package_manager] Mod \"Shown name\" has been mounted. (package_name: {package}, version: , source: Mods)";

    private static string Validate(string name, string id) => $"[hashfs] {name}: Created and validated, 3 entries ({id})";
    private static string Mount(string path, string pool = "scs") => $"[fs] device {path} mounted to {pool} pool.";
    private static string Summary(string pool, int packs) => $"[ufs] {pool} pool: {packs} packs, 20 files, 4 dirs";

    internal sealed class LogFixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LinkEts2Nav-GameLog-");
        internal string DirectoryPath => directory.FullName;
        private string LogPath => Path.Combine(DirectoryPath, "game.log.txt");

        internal static string Lines(params string[] lines) =>
            string.Concat(lines.Select(line => Timestamp + line + "\r\n"));

        internal void AppendLines(params string[] lines) => AppendText(Lines(lines));

        internal FileStream OpenWriter(FileShare share = FileShare.ReadWrite | FileShare.Delete) =>
            new(LogPath, FileMode.Open, FileAccess.ReadWrite, share);

        internal static void AppendText(FileStream writer, string text)
        {
            writer.Seek(0, SeekOrigin.End);
            writer.Write(Encoding.UTF8.GetBytes(text));
            writer.Flush();
        }

        internal void AppendText(string text) => File.AppendAllText(LogPath, text);

        internal void AppendBytes(ReadOnlySpan<byte> bytes)
        {
            using var file = File.Open(LogPath, FileMode.Append, FileAccess.Write);
            file.Write(bytes);
        }

        internal void TruncateTo(string contents) => File.WriteAllText(LogPath, contents);

        internal void ReplaceWith(string contents)
        {
            var replacement = Path.Combine(DirectoryPath, "replacement.log");
            File.WriteAllText(replacement, contents);
            File.Move(replacement, LogPath, overwrite: true);
        }

        public void Dispose()
        {
            File.Delete(LogPath);
            File.Delete(Path.Combine(DirectoryPath, "replacement.log"));
            directory.Delete();
        }
    }
}
