using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

internal static class SpeechWorkerFixture
{
    internal static string Install(string host)
    {
        string assembly = SpeechWorker.AssemblyPath(host);
        string folder = Directory.CreateDirectory(Path.GetDirectoryName(assembly)!).FullName;
        string source = typeof(SpeechPack).Assembly.Location;
        foreach (string extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            string file = Path.ChangeExtension(source, extension);
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }
        return assembly;
    }
}
