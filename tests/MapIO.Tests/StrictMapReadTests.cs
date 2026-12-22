using System.Text;
using TruckLib;
using TruckLib.ScsMap;

namespace MapIO.Tests;

public sealed class StrictMapReadTests
{
    [Fact]
    public void StrictReadsPropagateTheOriginalFailureWhileDefaultReadsContinue()
    {
        var files = new TwoDamagedSectors();
        var strict = new Map();
        var error = Assert.Throws<IOException>(() => strict.Read("/map/test", files, strict: true));
        Assert.Same(files.Failure, error);
        Assert.Equal(["/map/test/sec+0000+0000.desc"], files.Attempted);

        files.Attempted.Clear();
        var lenient = new Map();
        lenient.Read("/map/test", files);
        Assert.Equal(["/map/test/sec+0000+0000.desc", "/map/test/sec+0001+0000.desc"], files.Attempted);
        Assert.Equal(2, lenient.Sectors.Count);
    }

    private sealed class TwoDamagedSectors : IFileSystem
    {
        internal readonly List<string> Attempted = [];
        internal readonly IOException Failure = new("Cannot read the sector description.");
        public char DirectorySeparator => '/';
        public IList<string> GetFiles(string path) => [path + "/sec+0000+0000.base", path + "/sec+0001+0000.base"];
        public bool FileExists(string path) => false;
        public Stream Open(string path)
        {
            Attempted.Add(path);
            throw Failure;
        }

        public string GetParent(string path) => throw new NotSupportedException();
        public bool DirectoryExists(string path) => throw new NotSupportedException();
        public byte[] ReadAllBytes(string path) => throw new NotSupportedException();
        public string ReadAllText(string path) => throw new NotSupportedException();
        public string ReadAllText(string path, Encoding encoding) => throw new NotSupportedException();
    }
}
