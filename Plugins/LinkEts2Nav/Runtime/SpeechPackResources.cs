using System.Collections.Frozen;
using System.Security.Cryptography;
using LinkEts2Nav.Runtime.SpeechFiles;

namespace LinkEts2Nav.Runtime;

/// <summary>A content-addressed, validated generation shared by direct playback and the worker.</summary>
internal sealed record SpeechPackResources(string Directory,IReadOnlyDictionary<string,string> Fixed,
    IReadOnlyDictionary<string,string> Names)
{
    private static readonly string[] Parts=["","CityNames","Navigation","Journey"];
    private static SpeechPackResources Empty(string cache) => new(Path.Combine(cache,"empty"),
        FrozenDictionary<string,string>.Empty,FrozenDictionary<string,string>.Empty);

    internal static SpeechPackResources Capture(string directory,string cache,CancellationToken token=default,
        Action<string,Exception>? reportInvalid=null)
    {
        var manifests=new List<(string Part,byte[] Data)>();
        foreach(string part in Parts)
        {
            token.ThrowIfCancellationRequested();
            string location=Path.Combine(directory,part);
            string manifest=Path.Combine(location,"manifest.json");
            try
            {
                if(reportInvalid is not null)_=LoadPart(location,part,token);
                if(!File.Exists(manifest))continue;
                bool names=part=="CityNames";
                _=SpeechPackFormat.ReadManifest(manifest,names?SpeechPackFormat.MaximumNameEntries:null,
                    names?SpeechPackFormat.MaximumNameManifestBytes:null,token);
                manifests.Add((part,File.ReadAllBytes(manifest)));
            }
            catch(Exception error) when(reportInvalid is not null&&SpeechPackFormat.IsReadFailure(error))
            {reportInvalid(location,error);}
        }
        if(manifests.Count==0)return Empty(cache);
        string identity=string.Join("-",manifests.Select(m=>m.Part+Convert.ToHexString(SHA256.HashData(m.Data))));
        string version=Path.Combine(cache,Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity))));
        if(System.IO.Directory.Exists(version))return Read(version,token);

        string stage=Path.Combine(cache,"new-"+Guid.NewGuid().ToString("N"));
        try
        {
            foreach(var (part,data) in manifests)
            {
                token.ThrowIfCancellationRequested();
                string destination=Path.Combine(stage,part);
                System.IO.Directory.CreateDirectory(destination);
                string file=Path.Combine(destination,"manifest.json");
                File.WriteAllBytes(file,data);
                bool names=part=="CityNames";
                var manifest=SpeechPackFormat.ReadManifest(file,names?SpeechPackFormat.MaximumNameEntries:null,
                    names?SpeechPackFormat.MaximumNameManifestBytes:null,token);
                foreach(var entry in manifest.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    File.Copy(SpeechPackFormat.EntryPath(Path.Combine(directory,part),entry),Path.Combine(destination,entry.File));
                }
            }
            _=Read(stage,token);
            try { System.IO.Directory.Move(stage,version); }
            catch(IOException) when(System.IO.Directory.Exists(version)) { }
            return Read(version,token);
        }
        finally
        {
            if(System.IO.Directory.Exists(stage))System.IO.Directory.Delete(stage,recursive:true);
        }
    }

    private static IReadOnlyDictionary<string,string> LoadPart(string directory,string part,CancellationToken token)
        => part=="CityNames"?PreGeneratedSpeech.LoadNames(directory,cancellationToken:token)
            :PreGeneratedSpeech.Load(directory,cancellationToken:token);

    private static SpeechPackResources Read(string directory,CancellationToken token)
    {
        var fixedFiles=PreGeneratedSpeech.Load(directory,cancellationToken:token).ToFrozenDictionary(StringComparer.Ordinal);
        var names=PreGeneratedSpeech.LoadNames(Path.Combine(directory,"CityNames"),cancellationToken:token)
            .ToFrozenDictionary(StringComparer.Ordinal);
        foreach(string part in Parts.Skip(2))
            PreGeneratedSpeech.Load(Path.Combine(directory,part),cancellationToken:token);
        return new(directory,fixedFiles,names);
    }
}
