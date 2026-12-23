using System.Text;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace LinkEts2Nav.Map;

internal static class SectorKeyframe
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Encode(MapSource? source, ReadOnlySpan<byte> coordinates)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Utf8);
        writer.Write(source.HasValue);
        if (source is { } map)
        {
            writer.Write(map.MapPath);
            WritePaths(writer, map.ExtraSectorSources);
            WritePaths(writer, map.OfficialArchivePaths);
        }
        writer.Write(coordinates);
        return stream.ToArray();
    }

    internal static (MapSource? Source, ReadOnlyMemory<byte> Coordinates) Decode(ReadOnlyMemory<byte> data)
    {
        using var stream = new MemoryStream(data.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Utf8);
        MapSource? source = reader.ReadByte() switch
        {
            0 => null,
            1 => (reader.ReadString(), ReadPaths(reader), ReadPaths(reader)),
            _ => throw new InvalidDataException("GDM 关键帧的地图来源标记无效。")
        };

        var coordinates = data[(int)stream.Position..];
        if (source is null && coordinates.Length != sizeof(int))
            throw new InvalidDataException("缺少地图来源的 GDM 关键帧必须具有空区块列表。");
        return (source, coordinates);
    }

    internal static bool EqualSource(MapSource? first, MapSource? second) =>
        first is { } a && second is { } b
            ? a.MapPath == b.MapPath && a.ExtraSectorSources.SequenceEqual(b.ExtraSectorSources) &&
                a.OfficialArchivePaths.SequenceEqual(b.OfficialArchivePaths)
            : first.HasValue == second.HasValue;

    private static void WritePaths(BinaryWriter writer, IReadOnlyList<string> paths)
    {
        writer.Write(paths.Count);
        foreach (var path in paths)
            writer.Write(path);
    }

    private static string[] ReadPaths(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("GDM 关键帧的地图来源路径数量无效。");
        var paths = new string[count];
        for (var i = 0; i < count; i++)
            paths[i] = reader.ReadString();
        return paths;
    }
}
