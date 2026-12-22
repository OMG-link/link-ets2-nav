using static LinkEts2Nav.Input.GameReplayData;

namespace LinkEts2Nav.Input;

internal sealed partial class GameLogParser
{
    internal byte[] EncodeConfiguration() => Encode(writer =>
    {
        WriteReportedString(writer, buildRevision);
        writer.Write(map.Known);
        if (map.Known)
        {
            var loaded = map.Value!;
            WriteString(writer, loaded.Path);
            WriteItems(writer, loaded.ExtraSectorSources, source => WriteString(writer, source));
        }

        writer.Write(archivesReported);
        if (archivesReported)
            WriteItems(writer, archives, archive =>
            {
                WriteString(writer, archive.Pool);
                WriteString(writer, archive.Name);
                WriteReportedString(writer, archive.ValidationId);
                WriteString(writer, archive.Path);
            });

        writer.Write(modCount.HasValue);
        if (modCount is int count)
        {
            writer.Write(count);
            WriteItems(writer, modPaths, path => WriteString(writer, path));
        }
    });

    internal byte[] EncodeProgress(bool includeArchiveChecks = true) => Encode(writer =>
    {
        WriteItems(writer, validationIds.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).ToArray(), entry =>
        {
            // These keys are case insensitive in the parser.
            WriteString(writer, entry.Key.ToUpperInvariant());
            WriteString(writer, entry.Value);
        });

        WriteItems(writer, mountsSinceSummary.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray(), entry =>
        {
            WriteString(writer, entry.Key);
            var names = entry.Value.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            WriteItems(writer, names, name => WriteString(writer, name.ToUpperInvariant()));
        });

        writer.Write(loadingMap is not null);
        if (loadingMap is not null)
            WriteString(writer, loadingMap);
        WriteItems(writer, extraSectorSources, source => WriteString(writer, source));
        if (includeArchiveChecks)
            WriteItems(writer, archiveChecks.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray(), entry =>
            {
                WriteString(writer, entry.Key);
                writer.Write((byte)entry.Value);
            });
    });

    internal static GameLogParser Restore(ReadOnlyMemory<byte> configuration, ReadOnlyMemory<byte> progress,
        bool hasArchiveChecks)
    {
        var parser = new GameLogParser();
        var config = new GameReplayReader(configuration);
        parser.buildRevision = ReadReportedString(config);
        if (config.Boolean())
            parser.map = new(true, new(config.String(), Array.AsReadOnly(config.Items(config.String))));
        parser.archivesReported = config.Boolean();
        if (parser.archivesReported)
            parser.archives.AddRange(config.Items(() =>
                new GameLogArchive(config.String(), config.String(), ReadReportedString(config), config.String())));

        if (config.Boolean())
        {
            parser.modCount = config.Int32();
            parser.modPaths.AddRange(config.Items(config.String));
            if (parser.modCount < parser.modPaths.Count)
                throw new InvalidDataException("Invalid GameInput Mod collection progress.");
        }
        config.ExpectEnd();

        var pending = new GameReplayReader(progress);
        foreach (var (name, id) in pending.Items(() => (pending.String(), pending.String())))
            if (!parser.validationIds.TryAdd(name, id))
                throw new InvalidDataException("Duplicate GameInput archive validation.");
        foreach (var (pool, names) in pending.Items(() => (pending.String(), pending.Items(pending.String))))
        {
            var mounts = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            if (mounts.Count != names.Length || !parser.mountsSinceSummary.TryAdd(pool, mounts))
                throw new InvalidDataException("Duplicate GameInput archive mount.");
        }

        parser.loadingMap = pending.Boolean() ? pending.String() : null;
        parser.extraSectorSources.AddRange(pending.Items(pending.String));
        if (hasArchiveChecks)
        {
            foreach (var (pool, check) in pending.Items(() => (pending.String(), (ArchiveCheck)pending.Byte())))
                if (!IsOfficialPool(pool) || check > ArchiveCheck.Mismatched || !parser.archiveChecks.TryAdd(pool, check))
                    throw new InvalidDataException("Invalid GameInput official archive check.");
            if (parser.archives.Any(archive => !parser.archiveChecks.ContainsKey(archive.Pool)) ||
                parser.mountsSinceSummary.Keys.Any(pool => !parser.archiveChecks.ContainsKey(pool)))
                throw new InvalidDataException("Missing GameInput official archive check.");
        }
        else
        {
            foreach (var archive in parser.archives)
                parser.archiveChecks[archive.Pool] = ArchiveCheck.Waiting;
        }
        pending.ExpectEnd();
        return parser;
    }

    internal void PreserveArchiveChecks(GameLogParser previous)
    {
        foreach (var (pool, check) in previous.archiveChecks)
            archiveChecks[pool] = check;
    }

    private static void WriteReportedString(BinaryWriter writer, Reported<string?> value)
    {
        writer.Write(value.Known);
        if (!value.Known) return;
        writer.Write(value.Value is not null);
        if (value.Value is not null)
            WriteString(writer, value.Value);
    }

    private static Reported<string?> ReadReportedString(GameReplayReader reader) => reader.Boolean()
        ? new(true, reader.Boolean() ? reader.String() : null) : default;
}
