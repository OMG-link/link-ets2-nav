using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LinkEts2Nav.Map;

internal static class GameDatasetIdentity
{
    internal const string DefaultMap = "/map/europe.mbd";
    private const int IdentityEncodingVersion = 1;
    private const int FileBufferSize = 1 << 20;

    internal readonly record struct FileState(string Path, long Length, long LastWriteUtcTicks);

    internal sealed record ContentResource(string Name, string Sha256, bool IsDirectory = false);

    internal sealed record StrictIdentity(string GameBuild, string MapPath,
        IReadOnlyList<ContentResource> Archives, IReadOnlyList<ContentResource> Mods)
    {
        internal string Sha256 => Convert.ToHexString(Digest("strict", writer =>
        {
            writer.Write(GameBuild);
            writer.Write(MapPath);
            Add(Archives);
            Add(Mods);

            void Add(IReadOnlyList<ContentResource> mounts)
            {
                writer.Write(mounts.Count);
                foreach (var mount in mounts)
                {
                    writer.Write(mount.Name);
                    writer.Write(mount.IsDirectory);
                    writer.Write(mount.Sha256);
                }
            }
        }));
    }

    internal static FileState LocalFile(string path)
    {
        var file = new FileInfo(path);
        return new(file.FullName.Replace('\\', '/'), file.Length, file.LastWriteTimeUtc.Ticks);
    }

    internal static FileState[] LocalArchives(IReadOnlyList<string> archives, CancellationToken token = default)
        => archives.Select(path =>
        {
            token.ThrowIfCancellationRequested();
            return LocalFile(path);
        }).ToArray();

    internal static string NavigationIndex(string mapPath, IReadOnlyList<FileState> archives)
        => Convert.ToHexString(LocalDataset("navigation-index", mapPath, archives));

    internal static byte[] Associations(string mapPath, IReadOnlyList<FileState> archives, GameDefinitionFileSystem definitions)
        => LocalDataset("associations", mapPath, archives, writer =>
        {
            var files = definitions.Overrides.OrderBy(file => file.Key, StringComparer.Ordinal).ToArray();
            writer.Write(files.Length);
            foreach (var file in files)
            {
                writer.Write(file.Key);
                writer.Write(SHA256.HashData(file.Value));
            }
        });

    // File states are used only to recheck the loaded overlay. Its effective bytes determine the cache key.
    internal static byte[] DefinitionSourceState(IReadOnlyList<string> mods, CancellationToken token)
        => Digest("definition-source-state", writer =>
        {
            writer.Write(mods.Count);
            foreach (string mod in mods)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod));
                writer.Write(path.Replace('\\', '/'));
                bool directory = Directory.Exists(path);
                writer.Write(directory);
                if (directory)
                {
                    var files = GameDefinitionFileSystem.DefinitionFiles(path)
                        .OrderBy(file => file.VirtualPath, StringComparer.Ordinal).ToArray();
                    writer.Write(files.Length);
                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        writer.Write(file.VirtualPath);
                        WriteFile(writer, LocalFile(file.PhysicalPath));
                    }
                }
                else WriteFile(writer, LocalFile(path));
            }
        });

    internal static StrictIdentity Strict(string gameBuild, string mapPath, IReadOnlyList<string> archives,
        IReadOnlyList<string> mods, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(FileBufferSize);
        try
        {
            return new(gameBuild, GameResourceStore.Key(mapPath),
                archives.Select(path => Read(path, canBeDirectory: false)).ToArray(),
                mods.Select(path => Read(path, canBeDirectory: true)).ToArray());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        ContentResource Read(string path, bool canBeDirectory)
        {
            token.ThrowIfCancellationRequested();
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string name = Path.GetFileName(path);
            if (!canBeDirectory || !Directory.Exists(path)) return new(name, Convert.ToHexString(ReadFile(path)));
            var ordinaryFiles = Directory.EnumerateFiles(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Select(file =>
            {
                token.ThrowIfCancellationRequested();
                return (Physical: file, Relative: GameResourceStore.Key(Path.GetRelativePath(path, file))[1..]);
            });
            // The overlay starts at def itself, which may be a junction even though nested links are skipped.
            var files = GameDefinitionFileSystem.DefinitionFiles(path)
                .Select(file => (Physical: file.PhysicalPath, Relative: file.VirtualPath[1..]))
                .Concat(ordinaryFiles)
                .DistinctBy(file =>
                {
                    token.ThrowIfCancellationRequested();
                    return file.Relative;
                }, StringComparer.Ordinal)
                .OrderBy(file => file.Relative, StringComparer.Ordinal).ToArray();
            return new(name, Convert.ToHexString(Digest("directory-content", writer =>
            {
                writer.Write(files.Length);
                foreach (var file in files)
                {
                    writer.Write(file.Relative);
                    writer.Write(ReadFile(file.Physical));
                }
            })), IsDirectory: true);
        }

        byte[] ReadFile(string path)
        {
            token.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileBufferSize, FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int length;
            while ((length = stream.Read(buffer, 0, FileBufferSize)) != 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, length);
            }
            token.ThrowIfCancellationRequested();
            return hash.GetHashAndReset();
        }
    }

    // Recording and replay already use these exact legacy bytes.
    internal static string MountSignature(OfficialArchivePlan plan)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
            plan.ArchivePaths.Concat(plan.ModPaths).Append(plan.ProfileMarker)
                .Append(plan.ExpectedModCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown")))));

    internal sealed class SessionSignature
    {
        private OfficialArchivePlan? previous;
        private string? signature;

        internal string Get(OfficialArchivePlan plan)
        {
            if (previous is { } known && known.ExpectedModCount == plan.ExpectedModCount &&
                known.ProfileMarker == plan.ProfileMarker && known.ArchivePaths.SequenceEqual(plan.ArchivePaths) &&
                known.ModPaths.SequenceEqual(plan.ModPaths))
                return signature!;
            signature = MountSignature(plan);
            previous = plan;
            return signature;
        }

        internal void Reset()
        {
            previous = null;
            signature = null;
        }
    }

    private static byte[] LocalDataset(string kind, string mapPath, IReadOnlyList<FileState> archives,
        Action<BinaryWriter>? add = null)
        => Digest(kind, writer =>
        {
            writer.Write(GameResourceStore.Key(mapPath));
            writer.Write(archives.Count);
            foreach (var file in archives) WriteFile(writer, file);
            add?.Invoke(writer);
        });

    private static void WriteFile(BinaryWriter writer, FileState file)
    {
        writer.Write(file.Path);
        writer.Write(file.Length);
        writer.Write(file.LastWriteUtcTicks);
    }

    private static byte[] Digest(string kind, Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(IdentityEncodingVersion);
        writer.Write(kind);
        write(writer);
        writer.Flush();
        return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }
}
