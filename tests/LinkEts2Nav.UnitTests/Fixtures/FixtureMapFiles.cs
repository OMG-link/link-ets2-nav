using System.Text;
using TruckLib;

namespace LinkEts2Nav.UnitTests;

internal sealed class FixtureMapFiles(string root):IFileSystem
{
    public Dictionary<string,int> Reads {get;}=[];
    private string Local(string path)=>Path.Combine(root,path.TrimStart('/').Replace('/',Path.DirectorySeparatorChar));
    public char DirectorySeparator=>'/';
    public byte[] ReadAllBytes(string path){Reads[path]=Reads.GetValueOrDefault(path)+1;return File.ReadAllBytes(Local(path));}
    public Stream Open(string path)=>new MemoryStream(ReadAllBytes(path));
    public bool FileExists(string path)=>File.Exists(Local(path));
    public bool DirectoryExists(string path)=>Directory.Exists(Local(path));
    public IList<string> GetFiles(string path)
    {
        var directory=Local(path);
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory).Select(f=>"/"+Path.GetRelativePath(root,f).Replace('\\','/')).ToArray()
            : [];
    }
    public string GetParent(string path)=>path[..path.LastIndexOf('/')];
    public string ReadAllText(string path)=>Encoding.UTF8.GetString(ReadAllBytes(path));
    public string ReadAllText(string path,Encoding encoding)=>encoding.GetString(ReadAllBytes(path));
}
