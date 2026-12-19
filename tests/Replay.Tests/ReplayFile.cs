using System.Text;

namespace Replay.Tests;

// Parse the public file layout independently of the recorder.
internal sealed record ReplayFile(Guid Session, long Sequence, long Frame, byte Kind,
    (string Module, byte[] Data)[] Entries)
{
    internal static ReplayFile[] Read(string path) => Read(File.ReadAllBytes(path));

    internal static ReplayFile[] Read(byte[] bytes)
    {
        using var file = new MemoryStream(bytes);
        using var reader = new BinaryReader(file);
        var result = new List<ReplayFile>();
        while (file.Position < file.Length)
        {
            var start = file.Position;
            Assert.Equal("LNR1"u8.ToArray(), reader.ReadBytes(4));
            var length = reader.ReadInt32();
            var session = new Guid(reader.ReadBytes(16));
            var sequence = reader.ReadInt64();
            var frame = reader.ReadInt64();
            var kind = reader.ReadByte();
            var entries = new (string, byte[])[reader.ReadInt32()];
            for (var i = 0; i < entries.Length; i++)
            {
                var nameLength = reader.ReadInt32();
                var dataLength = reader.ReadInt32();
                entries[i] = (Encoding.UTF8.GetString(reader.ReadBytes(nameLength)), reader.ReadBytes(dataLength));
            }
            Assert.Equal(length, reader.ReadInt32());
            Assert.Equal(start + length, file.Position);
            result.Add(new ReplayFile(session, sequence, frame, kind, entries));
        }
        return result.ToArray();
    }
}
