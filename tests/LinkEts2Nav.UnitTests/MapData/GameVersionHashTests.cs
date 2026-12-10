using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LinkEts2Nav.Map;
using TruckLib.HashFs;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "MapData")]
public sealed class GameVersionHashTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void PersistentIdentitiesSelectOnlyTheirRequiredInputs()
    {
        InTemporaryDirectory(root =>
        {
            string first = Path.Combine(root, "base.scs");
            string second = Path.Combine(root, "dlc_east.scs");
            new HashFsV1Writer().Save(first);
            new HashFsV1Writer().Save(second);
            using var mount = new OfficialArchiveMount([first, second]);
            string earlier = Path.Combine(root, "earlier");
            string later = Path.Combine(root, "later");
            string hidden = Write(earlier, "def/economy_data.sii", "early");
            string effective = Write(later, "def/economy_data.sii", "later");
            string unrelated = Write(later, "readme.txt", "readme");
            string[] archives = [first, second];
            string[] mods = [earlier, later];

            var states = GameVersionHash.LocalArchives(archives, Token);
            string Index() => GameVersionHash.NavigationIndex(GameVersionHash.DefaultMap, states);
            byte[] Associations(params string[] order) => GameVersionHash.Associations(GameVersionHash.DefaultMap, states,
                GameDefinitionFileSystem.Create(mount.FileSystem, order));
            string Strict(string version = "1.62.3.3 revision", string map = GameVersionHash.DefaultMap)
                => GameVersionHash.Strict(version, map, archives, mods, Token).Sha256;

            string navigation = Index();
            byte[] associations = Associations(mods);
            string strict = Strict();
            Assert.Equal(navigation, GameVersionHash.NavigationIndex(@"map\europe.mbd", states));
            Assert.NotEqual(strict, Strict(version: "1.62.3.3 another revision"));
            Assert.NotEqual(strict, Strict(map: "/map/custom.mbd"));
            Assert.NotEqual(navigation, GameVersionHash.NavigationIndex("/map/custom.mbd", states));
            Assert.NotEqual(associations, GameVersionHash.Associations("/map/custom.mbd", states,
                GameDefinitionFileSystem.Create(mount.FileSystem, mods)));
            Assert.NotEqual(navigation, GameVersionHash.NavigationIndex(GameVersionHash.DefaultMap, states.Reverse().ToArray()));
            Assert.NotEqual(associations, GameVersionHash.Associations(GameVersionHash.DefaultMap, states.Reverse().ToArray(),
                GameDefinitionFileSystem.Create(mount.FileSystem, mods)));
            Assert.NotEqual(strict, GameVersionHash.Strict("1.62.3.3 revision", GameVersionHash.DefaultMap,
                archives.Reverse().ToArray(), mods, Token).Sha256);
            Assert.NotEqual(associations, Associations(later, earlier));
            Assert.NotEqual(strict, GameVersionHash.Strict("1.62.3.3 revision", GameVersionHash.DefaultMap,
                archives, [later, earlier], Token).Sha256);

            var sourceState = GameVersionHash.DefinitionSourceState(mods, Token);
            File.AppendAllText(unrelated, "!");
            Assert.Equal(sourceState, GameVersionHash.DefinitionSourceState(mods, Token));
            Assert.Equal(associations, Associations(mods));
            Assert.NotEqual(strict, Strict());
            File.AppendAllText(hidden, "!");
            Assert.NotEqual(sourceState, GameVersionHash.DefinitionSourceState(mods, Token));
            Assert.Equal(associations, Associations(mods));
            File.AppendAllText(effective, "!");
            Assert.NotEqual(associations, Associations(mods));
            Assert.Equal(navigation, Index());

            var touched = states.ToArray();
            touched[0] = touched[0] with { LastWriteUtcTicks = touched[0].LastWriteUtcTicks + 1 };
            Assert.NotEqual(navigation, GameVersionHash.NavigationIndex(GameVersionHash.DefaultMap, touched));
            Assert.NotEqual(Associations(mods), GameVersionHash.Associations(GameVersionHash.DefaultMap, touched,
                GameDefinitionFileSystem.Create(mount.FileSystem, mods)));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangedDefinitionSourcePreventsAssociationPublication(bool directoryMod)
    {
        InTemporaryDirectory(root =>
        {
            string archive = Path.Combine(root, "base.scs");
            string mod = Path.Combine(root, directoryMod ? "economy" : "economy.zip");
            string cache = Path.Combine(root, "cache");
            new HashFsV1Writer().Save(archive);
            ChangeMod("initial");
            using var mount = OfficialArchiveMount.FromGameLog(root,
                [$"[fs] device {archive} mounted to scs pool.", $"[fs] device {mod} mounted to mod pool."]);
            using var data = GameDataManager.FromMountedArchives(mount, cache);
            byte[] Fingerprint() => data.GetAssociationIdentity(Token)!;
            var original = Fingerprint();
            SignComponentPair[] pairs = [new(new SignIdentity(1, 0), 2)];

            SignComponentAssociations.OpenOrBuild(cache, Fingerprint, () => pairs, Token);
            SignComponentAssociations.OpenOrBuild(cache, Fingerprint, () => pairs, Token,
                version: CameraComponentAssociations.BuildVersion, camera: true);
            var files = Directory.GetFiles(cache).Order(StringComparer.Ordinal).ToArray();
            var saved = files.Select(File.ReadAllBytes).ToArray();
            Assert.Throws<InvalidDataException>(() => SignComponentAssociations.OpenOrBuild(cache, Fingerprint,
                () =>
                {
                    ChangeMod("replacement");
                    return [new(new SignIdentity(3), 4)];
                }, Token, forceRebuild: true));
            Assert.Equal(files, Directory.GetFiles(cache).Order(StringComparer.Ordinal));
            for (int i = 0; i < files.Length; i++) Assert.Equal(saved[i], File.ReadAllBytes(files[i]));

            using var refreshed = GameDataManager.FromMountedArchives(mount, cache);
            var next = refreshed.GetAssociationIdentity(Token)!;
            Assert.NotEqual(original, next);
            Assert.Null(SignComponentAssociations.TryOpen(cache, () => next, Token, null));
            Assert.Null(SignComponentAssociations.TryOpen(cache, () => next, Token, null,
                version: CameraComponentAssociations.BuildVersion, camera: true));

            void ChangeMod(string contents)
            {
                if (directoryMod)
                {
                    Write(mod, "def/economy_data.sii", contents);
                    return;
                }

                using var file = File.Create(mod);
                using var zip = new ZipArchive(file, ZipArchiveMode.Create);
                using var entry = new StreamWriter(zip.CreateEntry("def/economy_data.sii").Open());
                entry.Write(contents);
            }
        });
    }

    [Fact]
    public void StrictIdentitySurvivesRelocationButDetectsSameSizeAndTimestampChanges()
    {
        InTemporaryDirectory(root =>
        {
            string first = Path.Combine(root, "first");
            string second = Path.Combine(root, "second");
            string a = Write(first, "base.scs", "data");
            string b = Write(second, "base.scs", "data");
            string zipA = Write(first, "economy.zip", "package");
            string zipB = Write(second, "economy.zip", "package");
            Write(first, "directory/def/two.sui", "second");
            Write(first, "directory/def/one.sii", "initial");
            Write(second, "directory/def/one.sii", "initial");
            string definition = Write(second, "directory/def/two.sui", "second");
            var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(a, time);
            File.SetLastWriteTimeUtc(b, time);

            GameVersionHash.StrictIdentity Identify(string archive, string zip, string installation)
                => GameVersionHash.Strict("game", GameVersionHash.DefaultMap,
                    [archive], [zip, Path.Combine(installation, "directory")], Token);

            var original = Identify(a, zipA, first);
            Assert.Equal(original.Sha256, Identify(b, zipB, second).Sha256);
            Assert.Equal(Convert.ToHexString(SHA256.HashData("data"u8)), Assert.Single(original.Archives).Sha256);
            File.WriteAllText(definition, "change");
            Assert.NotEqual(original.Sha256, Identify(b, zipB, second).Sha256);
            File.WriteAllText(definition, "second");
            var fileState = GameVersionHash.LocalFile(b);
            File.WriteAllText(b, "edit");
            File.SetLastWriteTimeUtc(b, time);
            Assert.Equal(fileState, GameVersionHash.LocalFile(b));
            Assert.NotEqual(original.Sha256, Identify(b, zipB, second).Sha256);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                GameVersionHash.Strict("game", GameVersionHash.DefaultMap, [b], [], cancelled.Token));
        });
    }

    [Fact]
    public void SameSignatureInputsReuseTheResultAndLegacyBytes()
    {
        var plan = new OfficialArchivePlan(["base.scs", "dlc.scs"], true, ["profile.zip"]) { ProfileMarker = "7:active" };
        string legacy = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("base.scs\ndlc.scs\nprofile.zip\n7:active\nunknown")));
        var cache = new GameVersionHash.SessionSignature();
        string first = cache.Get(plan);
        Assert.Equal(legacy, plan.Signature);
        Assert.Equal(legacy, first);
        Assert.Same(first, cache.Get(plan with { ArchivePaths = plan.ArchivePaths.ToArray(), ModPaths = plan.ModPaths.ToArray() }));
        Assert.NotEqual(first, cache.Get(plan with { ArchivePaths = plan.ArchivePaths.Reverse().ToArray() }));
        Assert.NotEqual(first, cache.Get(plan with { ModPaths = ["second.zip"] }));
        Assert.NotEqual(first, cache.Get(plan with { ExpectedModCount = 1 }));
        Assert.NotEqual(first, cache.Get(plan with { ProfileMarker = "" }));
        cache.Reset();
        Assert.Equal(first, cache.Get(plan));
    }

    private static string Write(string root, string relative, string content)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static void InTemporaryDirectory(Action<string> test)
    {
        var folder = Directory.CreateTempSubdirectory("game-version-hash-");
        try { test(folder.FullName); }
        finally { folder.Delete(recursive: true); }
    }
}
