using System.Collections.Frozen;
using System.Security.Cryptography;

namespace LinkEts2Nav.Map;

/// <summary>The only persisted map facts are the UIDs of components inside checkpoint areas.</summary>
internal static class BorderStationCache
{
    internal const int BuildVersion=1;
    private const ulong Magic=0x315244524F424156; // VABORDR1
    private const int DigestBytes=32;

    private static string FileName(string directory,byte[] identity,int version)
        =>Path.Combine(directory,$"{Convert.ToHexString(identity)}.border.v{version}.bin");

    internal static IReadOnlySet<ulong>? TryOpen(string? directory,Func<byte[]>? fingerprint,
        CancellationToken token,Action<string>? report,int version=BuildVersion)
    {
        token.ThrowIfCancellationRequested();
        if(directory is null||fingerprint is null)return null;
        var identity=fingerprint();
        IReadOnlySet<ulong> result;
        try { result=Read(FileName(directory,identity,version),identity,token,version); }
        catch(Exception e) when(e is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or EndOfStreamException)
        { return null; }
        VerifyInputs(identity,fingerprint,token);
        report?.Invoke($"Border association cache hit: {result.Count} components.");
        return result;
    }

    internal static IReadOnlySet<ulong> Build(string? directory,Func<byte[]>? fingerprint,
        CancellationToken token,Action<string>? report,Func<IReadOnlySet<ulong>> build,int version=BuildVersion)
    {
        token.ThrowIfCancellationRequested();
        if(directory is null||fingerprint is null)return build();
        byte[] identity=fingerprint();
        var inside=build();
        Directory.CreateDirectory(directory);
        string file=FileName(directory,identity,version);
        string temporary=file+$".{Guid.NewGuid():N}.tmp";
        try
        {
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var writer=new BinaryWriter(stream))
            using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                writer.Write(Magic);
                writer.Write(version);
                writer.Write(identity);
                writer.Write(inside.Count);
                Span<byte> row=stackalloc byte[sizeof(ulong)];
                foreach(ulong uid in inside.Order())
                {
                    token.ThrowIfCancellationRequested();
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(row,uid);
                    hash.AppendData(row);
                    writer.Write(row);
                }
                writer.Write(hash.GetHashAndReset());
                writer.Flush();
                stream.Flush(flushToDisk:true);
            }
            var verified=Read(temporary,identity,token,version);
            VerifyInputs(identity,fingerprint,token);
            File.Move(temporary,file,overwrite:true);
            report?.Invoke($"Border association cache write and validation: {verified.Count} components.");
            return verified;
        }
        finally { File.Delete(temporary); }
    }

    private static IReadOnlySet<ulong> Read(string path,byte[] identity,CancellationToken token,int version)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        using var reader=new BinaryReader(stream);
        if(reader.ReadUInt64()!=Magic||reader.ReadInt32()!=version||!reader.ReadBytes(DigestBytes).AsSpan().SequenceEqual(identity))
            throw new InvalidDataException("Invalid border association cache identity.");
        int count=reader.ReadInt32();
        if(count<0||stream.Length!=stream.Position+(long)count*sizeof(ulong)+DigestBytes)
            throw new InvalidDataException("Invalid border association cache length.");
        var values=new ulong[count];
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> row=stackalloc byte[sizeof(ulong)];
        for(int index=0;index<count;index++)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(row);
            hash.AppendData(row);
            ulong uid=System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(row);
            if(uid==0||index>0&&uid<=values[index-1])throw new InvalidDataException("Unordered border station component UIDs.");
            values[index]=uid;
        }
        if(!reader.ReadBytes(DigestBytes).AsSpan().SequenceEqual(hash.GetHashAndReset()))
            throw new InvalidDataException("Invalid border association cache checksum.");
        return values.ToFrozenSet();
    }

    private static void VerifyInputs(byte[] expected,Func<byte[]> fingerprint,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!expected.AsSpan().SequenceEqual(fingerprint()))
            throw new InvalidDataException("Map inputs changed while preparing border station associations.");
    }
}
