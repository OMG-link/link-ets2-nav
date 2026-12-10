using System.IO.Compression;
using System.Text;
using TruckLib;
namespace LinkEts2Nav.Map;

/// <summary>Read-only definition overlay; geometric resources continue to use the approved official mount.</summary>
internal sealed class GameDefinitionFileSystem(IFileSystem original, Dictionary<string,byte[]> overrides) : IFileSystem
{
    public char DirectorySeparator => '/';
    private static string Key(string path) => GameResourceStore.Key(path);
    internal IReadOnlyDictionary<string, byte[]> Overrides => overrides;

    private static bool IsDefinition(string key) => key.StartsWith("/def/", StringComparison.Ordinal)
        && Path.GetExtension(key) is ".sii" or ".sui";

    internal static IEnumerable<(string PhysicalPath, string VirtualPath)> DefinitionFiles(string mod)
    {
        string root = Path.Combine(mod, "def");
        if (!Directory.Exists(root)) yield break;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (string path in Directory.EnumerateFiles(root, "*", options))
        {
            string key = Key(Path.GetRelativePath(mod, path));
            if (IsDefinition(key)) yield return (path, key);
        }
    }
    public bool FileExists(string path) => overrides.ContainsKey(Key(path)) || original.FileExists(path);
    public bool DirectoryExists(string path) => overrides.Keys.Any(p=>p.StartsWith(Key(path)+"/",StringComparison.Ordinal)) || original.DirectoryExists(path);
    public IList<string> GetFiles(string path) => original.GetFiles(path).Concat(overrides.Keys.Where(p=>
        p.StartsWith(Key(path)+"/",StringComparison.Ordinal))).Distinct(StringComparer.Ordinal).ToList();
    public byte[] ReadAllBytes(string path) => overrides.TryGetValue(Key(path),out var bytes) ? bytes.ToArray() : original.ReadAllBytes(path);
    public string ReadAllText(string path) => ReadAllText(path,Encoding.UTF8);
    public string ReadAllText(string path,Encoding encoding)
    {
        using var stream=Open(path); using var reader=new StreamReader(stream,encoding,true);
        return reader.ReadToEnd();
    }
    public Stream Open(string path) => overrides.TryGetValue(Key(path),out var bytes) ? new MemoryStream(bytes,false) : original.Open(path);
    public string GetParent(string path) => original.GetParent(path);

    public static GameDefinitionFileSystem Create(IFileSystem original,IReadOnlyList<string> mods)
    {
        var files=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        long total=0;
        void Add(string key, Stream stream)
        {
            using var memory=new MemoryStream();
            byte[] buffer=new byte[8192]; int count;
            while((count=stream.Read(buffer,0,buffer.Length))>0)
            {
                memory.Write(buffer,0,count);
                if(memory.Length>4*1024*1024) throw new InvalidDataException("Mod definition exceeds 4 MiB.");
            }
            total+=memory.Length;
            if(total>64*1024*1024) throw new InvalidDataException("Mod definition overlay exceeds 64 MiB.");
            files[key]=memory.ToArray();
        }
        // Game log mount order is low to high priority, as with the official AssetLoader.
        foreach(string mod in mods)
        {
            if(Directory.Exists(mod))
            {
                foreach (var (path, key) in DefinitionFiles(mod))
                {
                    using var stream = File.OpenRead(path);
                    Add(key, stream);
                }
            }
            else
            {
                using var zip = ZipFile.OpenRead(mod);
                foreach (var entry in zip.Entries.Where(entry => entry.Name.Length != 0))
                {
                    string name = entry.FullName.Replace('\\', '/');
                    if (!name.StartsWith("def/", StringComparison.Ordinal)) continue;
                    string key = Key(name);
                    if (!IsDefinition(key)) continue;
                    using var stream = entry.Open();
                    Add(key, stream);
                }
            }
        }
        return new GameDefinitionFileSystem(original,files);
    }
}
