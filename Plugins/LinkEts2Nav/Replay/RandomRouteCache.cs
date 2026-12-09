using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LinkEts2Nav.Runtime;

internal sealed record RouteReplayTransport(TransportKind Kind, string Source, string Target);
internal sealed record RouteReplaySignal(TransportKind Kind, bool Flag, string Source, string Target);
internal sealed record RouteReplayStep(ulong Owner, ulong From, ulong To, string Type, int Entry, int Exit,
    int Inputs, int Outputs, double Meters, IReadOnlyList<int>? Curves, bool? Forward, int? NativeEntry, int? NativeExit, RouteReplayTransport? Transport)
{
    internal static RouteReplayStep FromStep(Map.RandomRouteStep step) => new(step.Owner, step.From, step.To,
        step.Transport is not null ? "transport" : step.Station is not null ? "station" : step.Road is null ? "prefab" : "road",
        step.Entry, step.Exit, step.Inputs, step.Outputs, step.Meters, step.Lane?.CurveIndices,
        step.Road is {} road ? step.From == road.Node.Uid : null,
        step.Lane?.EntryLane ?? step.RoadSlot, step.Lane?.ExitLane ?? step.RoadSlot,
        step.Transport is {} leg ? new(leg.Source.Train ? TransportKind.Train : TransportKind.Ferry, leg.Source.Id, leg.Target.Id) : null);
}

internal sealed record RouteReplayFrame(int Visit, double Fraction, int Start, int Count, long Ticks,
    double X, double Y, double Z, double Heading, double Speed, double Remaining,
    RouteReplaySignal? Signal = null, bool Arrival = false)
{
    internal DateTimeOffset Time => DateTimeOffset.UnixEpoch.AddTicks(Ticks);
    internal VehicleSnapshot Vehicle() => new(X, Y, Z, Heading, Speed, Remaining, true, false, (ulong)Ticks / 10, Time);
}

internal sealed record RandomRouteInput(int Number, long Attempt, bool StartCompany, bool GoalCompany,
    RouteNode[] Nodes, RouteReplayStep[] Steps, RouteReplayFrame[] Frames)
{
    internal string Key => string.Join('-', Nodes.Select(node => node.Uid.ToString("X16")));
}

internal sealed record RouteCacheResource(string Name, string Sha256);
internal sealed record RouteCacheMount(string Version, RouteCacheResource[] Archives, RouteCacheResource[] Mods)
{
    internal static RouteCacheMount Identify(string version, IEnumerable<string> archives, IEnumerable<string> mods,
        CancellationToken token = default)
    {
        RouteCacheResource Read(string path)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            var buffer = new byte[1 << 20];
            int length;
            while ((length = stream.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, length);
            }
            return new(Path.GetFileName(path), Convert.ToHexString(hash.GetHashAndReset()));
        }
        return new(version, archives.Select(Read).ToArray(), mods.Select(Read).ToArray());
    }
}

internal sealed record RouteCacheRequest(string Path, RouteCacheMount Mount, bool Read);

internal static class RandomRouteCache
{
    private const int Format = 1;
    private sealed record Document(int Format, int Seed, RouteCacheMount Mount, string Sha256, RandomRouteInput[] Routes);
    internal static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new HexUidConverter(), new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static void Write(string path, RouteCacheMount mount, int seed, RandomRouteInput[] routes, CancellationToken token = default)
    {
        ValidateRoutes(routes);
        var document = new Document(Format, seed, mount, Fingerprint(seed, routes, token), routes);
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(stream, document, Json);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static (int Seed, RandomRouteInput[] Routes) Read(string path, RouteCacheMount mount, int count, CancellationToken token = default)
    {
        Document document;
        try
        {
            using var stream = File.OpenRead(path);
            document = JsonSerializer.Deserialize<Document>(stream, Json)
                ?? throw new InvalidDataException("路线缓存为空。");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"路线缓存格式损坏：{path}，{error.Message}", error);
        }
        if (document.Format != Format) throw new InvalidDataException($"无法读取路线缓存格式 {document.Format}。");
        if (document.Mount is not {} saved || saved.Version != mount.Version ||
            saved.Archives is null || !saved.Archives.SequenceEqual(mount.Archives) ||
            saved.Mods is null || !saved.Mods.SequenceEqual(mount.Mods))
            throw new InvalidDataException("路线缓存的地图版本、归档或模组内容及挂载顺序与当前地图不一致。");
        ValidateRoutes(document.Routes);
        if (document.Sha256 != Fingerprint(document.Seed, document.Routes, token))
            throw new InvalidDataException("路线缓存输入的校验和不匹配。");
        if (document.Routes.Length < count)
            throw new InvalidDataException($"路线缓存只有 {document.Routes.Length} 条，请求了 {count} 条。");
        return (document.Seed, document.Routes[..count]);
    }

    private static string Fingerprint(int seed, RandomRouteInput[] routes, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(seed, Json));
        foreach (var route in routes)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(route, Json));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void ValidateRoutes(RandomRouteInput[] routes)
    {
        if (routes is null || routes.Length == 0) throw new InvalidDataException("路线缓存没有样本。");
        for (int index = 0; index < routes.Length; index++)
        {
            var route = routes[index];
            void Fits([DoesNotReturnIf(false)] bool condition, string detail)
            {
                if (!condition) throw new InvalidDataException($"路线缓存样本 {index + 1} 无效：{detail}");
            }

            Fits(route is { Nodes: { Length: > 1 }, Steps: { Length: > 0 }, Frames: { Length: > 0 } }
                && route.Number == index + 1 && route.Attempt > 0
                && route.Nodes.Length == route.Steps.Length + 1, "样本编号或输入不完整");
            var nodes = route!.Nodes;
            var steps = route.Steps;
            Fits(nodes.All(node => node is not null && node.Uid != 0 && float.IsFinite(node.DistanceToEndMeters)
                && float.IsFinite(node.TimeToEndSeconds)) && nodes[^1].DistanceToEndMeters == 0
                && nodes[^1].TimeToEndSeconds == 0, "路线节点或终点数据无效");
            for (int i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                Fits(step is not null && step.Owner != 0 && step.From == nodes[i].Uid && step.To == nodes[i + 1].Uid
                    && nodes[i].DistanceToEndMeters > nodes[i + 1].DistanceToEndMeters
                    && nodes[i].TimeToEndSeconds >= nodes[i + 1].TimeToEndSeconds
                    && double.IsFinite(step.Meters) && step.Meters >= 0
                    && step.Type is "road" or "prefab" or "station" or "transport"
                    && (step.Type == "transport") == (step.Transport is not null)
                    && (step.Type == "road") == step.Forward.HasValue
                    && (step.NativeEntry.HasValue && step.NativeExit.HasValue) == (step.Type is "road" or "prefab"), $"路段 {i} 与节点或方向不符");
                if (step!.Transport is {} leg)
                    Fits(i > 0 && i + 1 < steps.Length && steps[i - 1]?.Type == "station" && steps[i + 1]?.Type == "station"
                        && !string.IsNullOrWhiteSpace(leg.Source) && !string.IsNullOrWhiteSpace(leg.Target)
                        && leg.Source != leg.Target, $"运输路段 {i} 缺少站内接驳或站点");
            }
            long previousTime = -1;
            int previousVisit = 0;
            int previousStart = 0;
            var arrivals = new HashSet<int>();
            var signals = new Dictionary<int, List<RouteReplaySignal>>();
            foreach (var frame in route.Frames)
            {
                Fits(frame is not null && frame.Visit >= previousVisit && frame.Visit <= previousVisit + 1 && frame.Visit < steps.Length
                    && frame.Start >= previousStart && frame.Start <= frame.Visit + 1 && frame.Start < nodes.Length
                    && frame.Count == nodes.Length - frame.Start
                    && frame.Ticks > previousTime && frame.Ticks < (DateTimeOffset.MaxValue - DateTimeOffset.UnixEpoch).Ticks
                    && double.IsFinite(frame.Fraction) && frame.Fraction is >= 0 and <= 1
                    && frame.Vehicle().IsFinite && frame.Speed >= 0 && frame.Remaining >= 0
                    && frame.Remaining <= nodes[frame.Start].DistanceToEndMeters + .01, $"回放帧的节点范围、位置或时间无效");
                var leg = steps[frame!.Visit].Transport;
                if (leg is null)
                    Fits(!frame.Arrival && frame.Signal is null && frame.Start <= frame.Visit, $"陆路帧 {frame.Visit} 含运输事件");
                else
                {
                    if (!signals.TryGetValue(frame.Visit, out var evidence)) signals[frame.Visit] = evidence = [];
                    if (frame.Arrival)
                        Fits(frame.Start == frame.Visit + 1 && frame.Signal is null && evidence.Count == 2 && arrivals.Add(frame.Visit),
                            $"运输路段 {frame.Visit} 到达帧与遥测不符");
                    else
                    {
                        Fits(!arrivals.Contains(frame.Visit) && frame.Start == frame.Visit - 1
                            && frame.Signal is {} signal && signal.Kind == leg.Kind
                            && signal.Source == leg.Source && signal.Target == leg.Target
                            && frame.Speed == 0, $"运输路段 {frame.Visit} 遥测与节点或站点不符");
                        evidence.Add(frame.Signal!);
                        Fits(evidence.Count <= 2 && evidence[0] == frame.Signal, $"运输路段 {frame.Visit} 遥测不连续");
                    }
                }
                previousTime = frame.Ticks;
                previousVisit = frame.Visit;
                previousStart = frame.Start;
            }
            Fits(route.Frames[0].Visit == 0 && previousVisit == steps.Length - 1
                && arrivals.Count == steps.Count(step => step.Transport is not null), "回放帧或运输记录不完整");
        }
    }

    private sealed class HexUidConverter : JsonConverter<ulong>
    {
        public override ulong Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: 16 } value
            && ulong.TryParse(value, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var uid)
                ? uid : throw new JsonException("UID must be a 16-digit hexadecimal string.");

        public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("X16"));
    }
}
