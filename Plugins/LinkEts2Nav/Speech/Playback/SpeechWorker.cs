using System.Diagnostics;
using System.Text;

namespace LinkEts2Nav.Runtime;

internal static class SpeechWorker
{
    internal const string RelativeAssemblyPath = "Tools/LinkEts2Nav.Speech/LinkEts2Nav.Speech.dll";

    internal static string AssemblyPath(string hostDirectory) => Path.GetFullPath(RelativeAssemblyPath, hostDirectory);

    internal static string MissingMessage(string assembly) => $"Bundled speech worker DLL is missing ({assembly}).";

    internal static string MissingPlayerMessage(string assembly) => $"缺少随导航安装的语音工具 DLL（{assembly}）。";

    internal static string StartFailureMessage(string assembly, string reason) => $"Could not start the speech worker ({assembly}): {reason}";

    internal static string StartFailurePlayerMessage(string assembly) => $"语音工具无法启动（{assembly}）。";

    internal static ProcessStartInfo CreateStartInfo(string assembly)
    {
        string launcher = Path.ChangeExtension(assembly, ".exe");
        // The Windows apphost is bound to the DLL next to it. Self-contained releases carry their own .NET runtime.
        bool useLauncher = OperatingSystem.IsWindows() && File.Exists(launcher);
        var start = new ProcessStartInfo(useLauncher ? launcher : "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(assembly)!
        };
        if (useLauncher) start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        else start.ArgumentList.Add(assembly);
        return start;
    }
}
