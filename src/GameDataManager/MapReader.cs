using System.Numerics;
using System.Text;
using TruckLib;
using TruckLib.HashFs;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using TruckLib.Sii;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);
using NativeMap = TruckLib.ScsMap.Map;
using NativePrefab = TruckLib.ScsMap.Prefab;
using NativeRoad = TruckLib.ScsMap.Road;

namespace LinkEts2Nav.Map;

internal sealed class MapReader(MapSource source, CancellationToken stopping,
    Func<IFileSystem, IFileSystem>? wrapSectorFiles) : IDisposable
{
    private readonly List<IHashFsReader> archives = [];
    private readonly Dictionary<string, PrefabDescription> descriptions = new(StringComparer.Ordinal);
    private Dictionary<string, string>? prefabPaths;
    private IFileSystem? files;
    private Dictionary<SectorCoordinate, string>? sectorPaths;
    private string mapDirectory = "";
    private readonly Dictionary<string, int> sectorCounts = new(StringComparer.Ordinal);
    private byte[]? header;

    internal SectorResult LoadSector(SectorCoordinate coordinate)
    {
        string? path = null;
        try
        {
            stopping.ThrowIfCancellationRequested();
            EnsureMapSource();
            if (!sectorPaths!.TryGetValue(coordinate, out path))
                return new(coordinate, [], [], []);
            return ParseSector(coordinate, path);
        }
        catch (OperationCanceledException error) when (
            stopping.IsCancellationRequested && error.CancellationToken == stopping)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new InvalidDataException($"无法读取区块 ({coordinate.X}, {coordinate.Z})，来源 {path ?? source.MapPath}。", error);
        }
    }

    internal IReadOnlyList<SectorCoordinate> GetSectorCoordinates(Action<string, int> reportDirectory)
    {
        try { EnsureMapSource(); }
        finally
        {
            foreach (var (directory, count) in sectorCounts) reportDirectory(directory, count);
        }
        return sectorPaths!.Keys.ToArray();
    }

    private void EnsureMapSource()
    {
        if (files is not null) return;
        var sourceFiles = OpenArchives();
        try
        {
            sectorPaths = BuildSectorIndex(sourceFiles);
            files = sourceFiles;
        }
        catch
        {
            ReleaseArchives();
            throw;
        }
    }

    private IFileSystem OpenArchives()
    {
        try
        {
            for (var i = source.OfficialArchivePaths.Count - 1; i >= 0; i--)
            {
                stopping.ThrowIfCancellationRequested();
                archives.Add(HashFsReader.Open(source.OfficialArchivePaths[i]));
            }
            return new AssetLoader(archives.ToArray());
        }
        catch
        {
            ReleaseArchives();
            throw;
        }
    }

    private Dictionary<SectorCoordinate, string> BuildSectorIndex(IFileSystem sourceFiles)
    {
        var path = source.MapPath;
        header = sourceFiles.FileExists(path) ? sourceFiles.ReadAllBytes(path) : null;
        mapDirectory = header is null ? path : sourceFiles.GetParent(path) + sourceFiles.DirectorySeparator
            + Path.GetFileNameWithoutExtension(path);

        var index = new Dictionary<SectorCoordinate, string>();
        var listings = source.ExtraSectorSources.Prepend(mapDirectory).Distinct(StringComparer.Ordinal).Select(directory =>
        {
            stopping.ThrowIfCancellationRequested();
            var paths = sourceFiles.GetFiles(directory).Where(p => Path.GetExtension(p) == ".base").ToArray();
            sectorCounts[directory] = paths.Length;
            return paths;
        }).ToArray();
        foreach (var paths in listings)
        {
            foreach (var file in paths)
            {
                var native = Sector.SectorCoordsFromSectorFilePath(file);
                var coordinate = new SectorCoordinate(native.X, native.Z);
                if (!index.TryAdd(coordinate, file))
                    throw new MapContractException($"区块 ({coordinate.X}, {coordinate.Z}) 同时出现在 {index[coordinate]} 和 {file}。");
            }
        }
        return index;
    }

    private SectorResult ParseSector(SectorCoordinate coordinate, string path)
    {
        var map = new NativeMap();
        IFileSystem subset = new BatchFiles(files!, source.MapPath, header, mapDirectory, path);
        if (wrapSectorFiles is not null) subset = wrapSectorFiles(subset);
        map.Read(source.MapPath, subset, [new(coordinate.X, coordinate.Z)], strict: true);
        var result = new SectorResult(coordinate, [], [], []);
        var nodes = new Dictionary<ulong, Node>();
        foreach (var item in map.MapItems.Values)
        {
            stopping.ThrowIfCancellationRequested();
            switch (item)
            {
                case NativeRoad road:
                    var start = GetNode(road.Node, road.Uid);
                    var end = GetNode(road.ForwardNode, road.Uid);
                    if (start.ForwardItemUid != road.Uid || start.BackwardItemUid == road.Uid ||
                        end.BackwardItemUid != road.Uid || end.ForwardItemUid == road.Uid)
                        throw new MapContractException($"道路 {road.Uid:X16} 的节点引用不一致。"
                            + $"起点 {start.Uid:X16} 后向 {start.BackwardItemUid:X16} 前向 {start.ForwardItemUid:X16}，"
                            + $"终点 {end.Uid:X16} 后向 {end.BackwardItemUid:X16} 前向 {end.ForwardItemUid:X16}。");
                    result.Roads.Add(new(road.Uid, start, end,
                        CreateCurve(start.Position, end.Position, start.Rotation, end.Rotation, road.Length)));
                    break;
                case NativePrefab prefab:
                    var model = prefab.Model.ToString();
                    var description = GetPrefabDescription(GetPrefabPath(model));
                    var prefabNodes = prefab.Nodes.Select(node => GetNode(node, prefab.Uid)).ToArray();
                    result.Prefabs.Add(PlacePrefab(prefab.Uid, prefab.Origin, prefabNodes, description));
                    break;
            }
        }
        return result;

        Node GetNode(INode reference, ulong owner)
        {
            if (reference is null || !map.Nodes.TryGetValue(reference.Uid, out var node))
                throw new MapContractException($"地图组件 {owner:X16} 缺少节点 {reference?.Uid:X16}。");
            if (nodes.TryGetValue(node.Uid, out var existing)) return existing;
            var converted = new Node(node.Uid, node.Position, node.Rotation, node.BackwardItem?.Uid ?? 0, node.ForwardItem?.Uid ?? 0);
            nodes.Add(node.Uid, converted);
            result.Nodes.Add(converted);
            return converted;
        }
    }

    internal static Prefab PlacePrefab(ulong uid, int origin, Node[] nodes, PrefabDescription description)
    {
        var controls = description.ControlNodes;
        if (nodes.Length == 0 || nodes.Length != controls.Count || (uint)origin >= (uint)controls.Count)
            throw description.InvalidInstance(uid, $"实例节点数为 {nodes.Length}，控制节点数为 {controls.Count}，基准下标为 {origin}。");
        var anchor = controls[origin];
        var localRotation = MathEx.GetNodeRotation(anchor.Direction);
        var rotation = Quaternion.Normalize(nodes[0].Rotation * Quaternion.Inverse(localRotation));
        var translation = nodes[0].Position - Vector3.Transform(anchor.Position, rotation);
        var interfaces = new Dictionary<ulong, Interface>(nodes.Length);
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (!interfaces.TryAdd(node.Uid, new(node, controls[(i + origin) % controls.Count])))
                throw description.InvalidInstance(uid, $"节点 {node.Uid:X16} 被多个接口引用。");
        }
        return new(uid, new(translation, rotation), description, interfaces);
    }

    private string GetPrefabPath(string model)
    {
        prefabPaths ??= BuildPrefabIndex();
        return prefabPaths.TryGetValue(model, out var path)
            ? path : throw new InvalidDataException($"预制件模型 {model} 缺少 PPD 路径。");
    }

    private Dictionary<string, string> BuildPrefabIndex()
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in files!.GetFiles("/def/world/"))
        {
            stopping.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".sii", StringComparison.OrdinalIgnoreCase) ||
                !(name == "prefab.sii" || name.StartsWith("prefab.", StringComparison.Ordinal)))
                continue;

            foreach (var unit in SiiFile.Open(path, files).Units.Where(unit => unit.Class == "prefab_model"))
            {
                if (!unit.Attributes.TryGetValue("prefab_desc", out var value)) continue;
                object boxed = value;
                var descriptor = Convert.ToString(boxed.GetType().GetProperty("Value")?.GetValue(boxed) ?? boxed,
                    System.Globalization.CultureInfo.InvariantCulture)?.Trim('"');
                if (!string.IsNullOrEmpty(descriptor))
                    index[unit.Name[(unit.Name.LastIndexOf('.') + 1)..]] = descriptor;
            }
        }
        return index;
    }

    private PrefabDescription GetPrefabDescription(string path)
    {
        var key = NormalizePath(path);
        if (descriptions.TryGetValue(key, out var existing)) return existing;
        var description = ParsePrefabDescription(key);
        descriptions.Add(key, description);
        return description;
    }

    private PrefabDescription ParsePrefabDescription(string path)
    {
        try
        {
            var native = PrefabDescriptor.Open(path, files);
            var curves = new List<NavCurve>(native.NavCurves.Count);
            foreach (var curve in native.NavCurves)
            {
                var previous = CheckCurveIndices(curve.PreviousLines, native.NavCurves.Count, allowEmptySlot: false);
                var next = CheckCurveIndices(curve.NextLines, native.NavCurves.Count, allowEmptySlot: false);
                var geometry = CreateCurve(curve.StartPosition, curve.EndPosition, curve.StartRotation, curve.EndRotation, curve.Length);
                curves.Add(new(geometry, previous, next));
            }

            var controls = new List<ControlNode>(native.Nodes.Count);
            foreach (var control in native.Nodes)
            {
                if (!IsFinite(control.Position) || !IsFinite(control.Direction))
                    throw new InvalidDataException("控制节点的位置或朝向无效。");
                var inputs = CheckCurveIndices(control.InputLines, curves.Count, allowEmptySlot: true);
                var outputs = CheckCurveIndices(control.OutputLines, curves.Count, allowEmptySlot: true);
                controls.Add(new(control.Position, control.Direction, inputs, outputs));
            }
            return new(path, controls, curves);
        }
        catch (Exception error)
        {
            throw new InvalidDataException($"无法解析 PPD {path}。", error);
        }
    }

    private static int[] CheckCurveIndices(IEnumerable<int> indices, int count, bool allowEmptySlot)
    {
        var values = indices.ToArray();
        foreach (var value in values)
            if (value >= count || value < (allowEmptySlot ? -1 : 0))
                throw new InvalidDataException($"导航线下标 {value} 超出 PPD 范围。");
        return values;
    }

    private static Curve CreateCurve(Vector3 start, Vector3 end, Quaternion startRotation, Quaternion endRotation, float length)
    {
        var direction = new Vector3(0, 0, -length);
        var startTangent = Vector3.Transform(direction, startRotation);
        var endTangent = Vector3.Transform(direction, endRotation);
        if (!float.IsFinite(length) || length < 0 || !IsFinite(start) || !IsFinite(end) ||
            !IsFinite(startTangent) || !IsFinite(endTangent))
            throw new InvalidDataException("曲线端点、朝向或原生长度无效。");
        return new(start, end, startTangent, endTangent);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static string NormalizePath(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) throw new InvalidDataException($"游戏资源路径 {path} 超出了根目录。");
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    public void Dispose()
    {
        ReleaseArchives();
        files = null;
        sectorPaths = null;
        sectorCounts.Clear();
        header = null;
        prefabPaths = null;
        descriptions.Clear();
    }

    private void ReleaseArchives()
    {
        foreach (var archive in archives) archive.Dispose();
        archives.Clear();
    }

    private sealed class BatchFiles(IFileSystem source, string mapPath, byte[]? header, string directory, string sector) : IFileSystem
    {
        public char DirectorySeparator => source.DirectorySeparator;
        public IList<string> GetFiles(string path) => path == directory ? [sector] : source.GetFiles(path);
        public bool FileExists(string path) => path == mapPath ? header is not null : source.FileExists(path);
        public Stream Open(string path) => path == mapPath && header is not null ? new MemoryStream(header, false) : source.Open(path);
        public string GetParent(string path) => source.GetParent(path);
        public bool DirectoryExists(string path) => source.DirectoryExists(path);
        public byte[] ReadAllBytes(string path) => source.ReadAllBytes(path);
        public string ReadAllText(string path) => source.ReadAllText(path);
        public string ReadAllText(string path, Encoding encoding) => source.ReadAllText(path, encoding);
    }
}

internal sealed class MapContractException(string message) : InvalidOperationException(message);
