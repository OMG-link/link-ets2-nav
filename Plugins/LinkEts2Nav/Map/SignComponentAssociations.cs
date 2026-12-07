using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

internal readonly record struct SignIdentity(ulong Uid, int Locator = -1) : IComparable<SignIdentity>
{
    public int CompareTo(SignIdentity other)
    {
        int byUid = Uid.CompareTo(other.Uid);
        return byUid != 0 ? byUid : Locator.CompareTo(other.Locator);
    }

    public override string ToString() => Locator < 0 ? Uid.ToString("X16") : FormattableString.Invariant($"ppd:{Uid:X16}:{Locator}");
}

internal readonly record struct SignComponentPair(SignIdentity Sign, ulong Component);
internal readonly record struct SignPosition(SignIdentity Id, Vector3 Position, Vector3 Direction = default);

/// <summary>The persistent payload contains only sign/component pairs. The indexes are derived on open.</summary>
internal sealed class SignComponentAssociations
{
    // Bump in the same commit as any change to the set of pairs produced from identical inputs.
    internal const int BuildVersion = 2;
    private const ulong CameraMagic = 0x314D414356414E; // NAVCAM1
    private const ulong Magic = 0x314E47495356414E; // NAVSIGN1
    private const int PairBytes = sizeof(ulong) * 2 + sizeof(int);
    private const int DigestBytes = 32;
    private const int HeaderBytes = sizeof(ulong) + sizeof(int) + DigestBytes + sizeof(int);
    private readonly ILookup<SignIdentity, ulong> bySign;
    private readonly ILookup<ulong, SignIdentity> byComponent;

    internal SignComponentAssociations(SignComponentPair[] pairs)
    {
        Pairs = pairs;
        bySign = pairs.ToLookup(pair => pair.Sign, pair => pair.Component);
        byComponent = pairs.ToLookup(pair => pair.Component, pair => pair.Sign);
    }

    internal IReadOnlyList<SignComponentPair> Pairs { get; }
    internal IEnumerable<ulong> Components(SignIdentity sign) => bySign[sign];
    internal IEnumerable<SignIdentity> Signs(ulong component) => byComponent[component];

    internal static SignComponentAssociations? TryOpen(string? directory, Func<byte[]>? fingerprint,
        CancellationToken token, Action<string>? report, int version = BuildVersion, bool camera = false)
    {
        token.ThrowIfCancellationRequested();
        if (directory is null || fingerprint is null) return null;
        var clock = Stopwatch.StartNew();
        byte[] identity = fingerprint();
        SignComponentAssociations cached;
        try { cached = new(Read(CacheFile(directory, identity, version, camera), identity, version, token, camera)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or EndOfStreamException)
        { return null; }
        token.ThrowIfCancellationRequested();
        if (!identity.AsSpan().SequenceEqual(fingerprint()))
            throw new InvalidDataException("Map inputs changed while opening component associations.");
        report?.Invoke($"{(camera ? "Camera" : "Sign")} association cache hit: {cached.Pairs.Count} pairs in {clock.Elapsed.TotalSeconds:F3}s.");
        return cached;
    }

    private static string CacheFile(string directory, byte[] identity, int version, bool camera)
        => Path.Combine(directory, $"{Convert.ToHexString(identity)}{(camera ? ".camera" : "")}.v{version}.bin");

    internal static SignComponentAssociations OpenOrBuild(string? directory, Func<byte[]>? fingerprint,
        Func<SignComponentPair[]> build, CancellationToken token, Action<string>? report = null,
        int version = BuildVersion, Action<SignComponentAssociations>? validate = null, bool forceRebuild = false,
        bool camera = false)
    {
        token.ThrowIfCancellationRequested();
        if (directory is null || fingerprint is null)
        {
            var associations = new SignComponentAssociations(build());
            token.ThrowIfCancellationRequested();
            validate?.Invoke(associations);
            return associations;
        }

        var clock = Stopwatch.StartNew();
        byte[] identity = fingerprint();
        string kind = camera ? "Camera" : "Sign";
        string file = CacheFile(directory, identity, version, camera);
        void CheckInputs()
        {
            token.ThrowIfCancellationRequested();
            if (!identity.AsSpan().SequenceEqual(fingerprint()))
                throw new InvalidDataException("Map inputs changed while preparing sign-component associations.");
        }

        SignComponentAssociations? cached = null;
        if (!forceRebuild)
        {
            try { cached = new(Read(file, identity, version, token, camera)); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or EndOfStreamException) { }
        }
        if (cached is not null)
        {
            report?.Invoke($"{kind} association cache hit: {cached.Pairs.Count} pairs in {clock.Elapsed.TotalSeconds:F3}s.");
            validate?.Invoke(cached);
            CheckInputs();
            return cached;
        }

        var pairs = build().Distinct().OrderBy(pair => pair.Sign).ThenBy(pair => pair.Component).ToArray();
        Directory.CreateDirectory(directory);
        string temporary = file + $".{Guid.NewGuid():N}.tmp";
        clock.Restart();
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                writer.Write(camera ? CameraMagic : Magic);
                writer.Write(version);
                writer.Write(identity);
                writer.Write(pairs.Length);
                Span<byte> row = stackalloc byte[PairBytes];
                foreach (var pair in pairs)
                {
                    token.ThrowIfCancellationRequested();
                    WritePair(row, pair);
                    hash.AppendData(row);
                    writer.Write(row);
                }
                writer.Write(hash.GetHashAndReset());
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            var validated = new SignComponentAssociations(Read(temporary, identity, version, token, camera));
            TimeSpan writeElapsed = clock.Elapsed;
            validate?.Invoke(validated);
            CheckInputs();
            File.Move(temporary, file, overwrite: true);
            report?.Invoke($"{kind} association cache write and validation: {validated.Pairs.Count} pairs in {writeElapsed.TotalSeconds:F3}s.");
            return validated;
        }
        finally { File.Delete(temporary); }
    }

    private static SignComponentPair[] Read(string file, byte[] identity, int version, CancellationToken token, bool camera)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt64() != (camera ? CameraMagic : Magic) || reader.ReadInt32() != version ||
            !reader.ReadBytes(DigestBytes).AsSpan().SequenceEqual(identity))
            throw new InvalidDataException("Invalid sign association cache identity.");
        int count = reader.ReadInt32();
        if (count < 0 || stream.Length != HeaderBytes + (long)count * PairBytes + DigestBytes)
            throw new InvalidDataException("Invalid sign association cache length.");

        var pairs = new SignComponentPair[count];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> row = stackalloc byte[PairBytes];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(row);
            hash.AppendData(row);
            var pair = ReadPair(row);
            if (pair.Sign.Uid == 0 || pair.Component == 0 || pair.Sign.Locator < (camera ? 0 : -1) ||
                i > 0 && (pair.Sign.CompareTo(pairs[i - 1].Sign) < 0 ||
                    pair.Sign == pairs[i - 1].Sign && (!camera && version >= 2 || pair.Component <= pairs[i - 1].Component)))
                throw new InvalidDataException("Invalid or unordered sign association cache record.");
            pairs[i] = pair;
        }

        if (!reader.ReadBytes(DigestBytes).AsSpan().SequenceEqual(hash.GetHashAndReset()))
            throw new InvalidDataException("Invalid sign association cache checksum.");
        return pairs;
    }

    private static void WritePair(Span<byte> row, SignComponentPair pair)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(row, pair.Sign.Uid);
        BinaryPrimitives.WriteInt32LittleEndian(row[8..], pair.Sign.Locator);
        BinaryPrimitives.WriteUInt64LittleEndian(row[12..], pair.Component);
    }

    private static SignComponentPair ReadPair(ReadOnlySpan<byte> row)
        => new(new(BinaryPrimitives.ReadUInt64LittleEndian(row),
                BinaryPrimitives.ReadInt32LittleEndian(row[8..])),
            BinaryPrimitives.ReadUInt64LittleEndian(row[12..]));
}

internal sealed class SignComponentShape
{
    internal const double Radius = 12.5;
    private readonly Func<Vector3, bool>? withinRoad;
    private readonly Lazy<SignOwnershipGeometry> ownership;
    internal SignReference? Reference(SignPosition sign) => ownership.Value.Reference(sign);
    private const double GridPadding = 0.0625;
    internal ulong Uid { get; }
    internal Vector2[][] Lines { get; }
    internal (double MinX, double MinZ, double MaxX, double MaxZ) Bounds { get; }

    internal SignComponentShape(ulong uid, IEnumerable<IReadOnlyList<Vector3>> lines,
        Func<SignOwnershipGeometry>? geometry = null, Func<Vector3, bool>? withinRoad = null)
    {
        Uid = uid;
        this.withinRoad = withinRoad;
        var source = lines.Where(line => line.Count >= 2).ToArray();
        ownership = new(geometry ?? (() => new(source.Select(line => new SignOwnershipGeometry.Line(line)))));
        Lines = source.Where(line => line.Count >= 2).Select(line =>
            line.Select(point => new Vector2(point.X, point.Z)).ToArray()).ToArray();
        double minX = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        foreach (var line in Lines)
        foreach (var p in line)
        {
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y))
                throw new NavigationContractException($"Component {uid:X16} has a nonfinite sign-association point.");
            minX = Math.Min(minX, p.X);
            minZ = Math.Min(minZ, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxZ = Math.Max(maxZ, p.Y);
        }
        double expanded = Radius + GridPadding;
        Bounds = (minX - expanded, minZ - expanded, maxX + expanded, maxZ + expanded);
    }

    internal bool WithinRadius(Vector3 point)
    {
        if (withinRoad is not null) return withinRoad(point);
        foreach (var line in Lines)
        for (int i = 1; i < line.Length; i++)
        {
            var a = line[i - 1];
            var b = line[i];
            double x = (double)point.X - a.X, z = (double)point.Z - a.Y;
            double dx = (double)b.X - a.X, dz = (double)b.Y - a.Y;
            double lengthSquared = dx * dx + dz * dz;
            double t = lengthSquared == 0 ? 0 : Math.Clamp((x * dx + z * dz) / lengthSquared, 0, 1);
            x -= t * dx;
            z -= t * dz;
            if (x * x + z * z <= Radius * Radius) return true;
        }
        return false;
    }
}

internal sealed class SignComponentGrid
{
    private const double CellSize = 128;
    private readonly Dictionary<(int X, int Z), List<ulong>> cells = [];
    private readonly Dictionary<ulong, SignComponentShape> components = [];

    internal SignComponentGrid(IEnumerable<SignComponentShape> geometry, CancellationToken token)
    {
        foreach (var component in geometry)
        {
            token.ThrowIfCancellationRequested();
            if (component.Lines.Length == 0) continue;
            components.Add(component.Uid, component);
            var bounds = component.Bounds;
            int lastX = Cell(bounds.MaxX), lastZ = Cell(bounds.MaxZ);
            for (int x = Cell(bounds.MinX); x <= lastX; x++)
            for (int z = Cell(bounds.MinZ); z <= lastZ; z++)
            {
                if (!cells.TryGetValue((x, z), out var list)) cells.Add((x, z), list = []);
                list.Add(component.Uid);
            }
        }
    }

    internal SignComponentPair[] Match(IEnumerable<SignPosition> signs, CancellationToken token)
    {
        var pairs = new List<SignComponentPair>();
        foreach (var sign in signs)
        {
            token.ThrowIfCancellationRequested();
            if (!float.IsFinite(sign.Position.X) || !float.IsFinite(sign.Position.Z))
                throw new NavigationContractException($"Sign {sign.Id} has a nonfinite position.");
            if (!cells.TryGetValue((Cell(sign.Position.X), Cell(sign.Position.Z)), out var candidates)) continue;
            ulong owner = 0;
            double score = double.PositiveInfinity;
            foreach (ulong uid in candidates)
            {
                var component = components[uid];
                if (!component.WithinRadius(sign.Position) || component.Reference(sign) is not { } reference
                    || reference.Score >= score) continue;
                owner = uid;
                score = reference.Score;
            }
            if (owner != 0) pairs.Add(new(sign.Id, owner));
        }
        return pairs.Distinct().OrderBy(pair => pair.Sign).ThenBy(pair => pair.Component).ToArray();
    }

    internal IEnumerable<ulong> SphereCandidates(Vector3 center, double radius)
    {
        var seen = new HashSet<ulong>();
        for (int x = Cell(center.X - radius); x <= Cell(center.X + radius); x++)
        for (int z = Cell(center.Z - radius); z <= Cell(center.Z + radius); z++)
            if (cells.TryGetValue((x, z), out var candidates))
                foreach (ulong uid in candidates)
                {
                    var bounds = components[uid].Bounds;
                    if (bounds.MinX <= center.X + radius && bounds.MaxX >= center.X - radius &&
                        bounds.MinZ <= center.Z + radius && bounds.MaxZ >= center.Z - radius && seen.Add(uid))
                        yield return uid;
                }
    }

    private static int Cell(double value) => checked((int)Math.Floor(value / CellSize));
}
