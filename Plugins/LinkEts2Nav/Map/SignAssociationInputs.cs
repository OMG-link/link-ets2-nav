using System.Security.Cryptography;
using System.Text;

namespace LinkEts2Nav.Map;

internal static class SignAssociationInputs
{
    internal static byte[] Fingerprint(string mapPath, IReadOnlyList<string> archives, IReadOnlyList<string> mods,
        CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(mapPath);
        AddMounts(archives);
        AddMounts(mods);
        writer.Flush();
        hash.AppendData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
        return hash.GetHashAndReset();

        void AddMounts(IReadOnlyList<string> paths)
        {
            writer.Write(paths.Count);
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                writer.Write(Path.GetFullPath(path));
                bool directory = Directory.Exists(path);
                writer.Write(directory);
                if (!directory)
                {
                    AddFile(path);
                    continue;
                }

                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                var files = Directory.EnumerateFiles(path, "*", options).Order(StringComparer.Ordinal).ToArray();
                writer.Write(files.Length);
                foreach (string file in files)
                {
                    writer.Write(Path.GetRelativePath(path, file));
                    AddFile(file);
                }
            }
        }

        void AddFile(string path)
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            writer.Write(file.Length);
            writer.Write(file.LastWriteTimeUtc.Ticks);
        }
    }
}
