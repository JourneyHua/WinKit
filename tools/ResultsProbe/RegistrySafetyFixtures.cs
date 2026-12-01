using WinKit.Services;

internal static class RegistrySafetyFixtures
{
    internal static void Run()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Windows\System32\rundll32.exe",
            @"C:\Windows\System32\msiexec.exe",
            @"C:\Windows\SysWOW64\mscoree.dll",
            @"C:\Tools\launcher.exe",
            @"C:\Program Files\Live App\server.exe",
            @"C:\Program Files\Live App\module.dll"
        };
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Tools" };
        var probes = 0;
        var safety = new RegistryCleanupSafety((path, directory) =>
        {
            probes++;
            path = path.Replace('/', '\\');
            if (path.StartsWith(@"C:\Denied", StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
            return (directory ? directories : files).Contains(path) ? CleanupPathState.Exists : CleanupPathState.Missing;
        }, raw => raw.Replace("%SystemRoot%", @"C:\Windows").Replace("%Tools%", @"C:\Tools").Replace("%Empty%", ""),
        [@"C:\Windows\System32", @"C:\Windows\SysWOW64", "%Tools%"]);

        var assertions = 0;
        void Expect(bool result, string message)
        {
            assertions++;
            if (!result) throw new InvalidOperationException("Registry safety: " + message);
        }
        void Command(string raw, CleanupPathState expected, string message, bool module = false) =>
            Expect(safety.InspectCommand(raw, module).State == expected, message);

        Command("rundll32.exe shell32.dll,Control_RunDLL", CleanupPathState.Exists, "Run command must resolve a bare System32 executable");
        Command("msiexec.exe /I{test}", CleanupPathState.Exists, "MSI maintenance registration must not be classified as missing");
        Command("mscoree.dll", CleanupPathState.Exists, "COM module must search SysWOW64", true);
        Command("launcher --background", CleanupPathState.Exists, "extensionless executable must resolve from PATH");
        Command(@"%SystemRoot%\System32\rundll32.exe shell32.dll,Control_RunDLL", CleanupPathState.Exists, "environment variables must expand before argument parsing");
        Command("\"C:\\Program Files\\Live App\\server.exe\" /Embedding", CleanupPathState.Exists, "quoted LocalServer32 arguments are not part of the executable path");
        Command(@"C:\Program Files\Live App\module.dll", CleanupPathState.Exists, "unquoted module paths may contain spaces", true);
        Command("\"C:\\Missing App\\server.exe\" /Embedding", CleanupPathState.Missing, "quoted absolute missing server supplies deletion evidence");
        Command(@"C:\Missing\server.exe", CleanupPathState.Missing, "an unquoted absolute path without arguments can be proved missing");
        Command(@"C:\Missing\server.exe --background", CleanupPathState.Unknown, "unquoted missing executable with extra tokens is ambiguous");
        Command(@"C:\Folder.exe Files\server.exe", CleanupPathState.Unknown, "an executable-looking directory prefix cannot prove the real executable missing");
        Command(@"C:\Missing\server.exe,0", CleanupPathState.Unknown, "resource suffix cannot prove an executable missing");
        Command("\"C:\\Missing\\module.dll\" argument", CleanupPathState.Unknown, "a module registration cannot contain executable arguments", true);
        Command(@"C:\Missing App\server.exe --background", CleanupPathState.Unknown, "ambiguous unquoted executable prefixes must not permit cleanup");
        Command(@"C:\Missing App\module.dll", CleanupPathState.Missing, "module paths do not use CreateProcess prefix guessing", true);
        Command(@"C:\Missing\launcher", CleanupPathState.Unknown, "extensionless absolute commands may resolve an implicit executable extension");
        Command("not-in-this-process-path.exe --run", CleanupPathState.Unknown, "a bare missing command may use App Paths or another launch environment");
        Command(@".\server.exe /Embedding", CleanupPathState.Unknown, "a relative path cannot prove absence");
        Command(@"%Unresolved%\server.exe", CleanupPathState.Unknown, "unresolved variables cannot prove absence");
        Command(@"C:\Denied\server.exe", CleanupPathState.Unknown, "access failure cannot prove absence");
        Command("\"C:\\Missing\\server.exe", CleanupPathState.Unknown, "an unmatched quote cannot prove absence");
        Command("\"C:\\Missing\\module.dll\",0", CleanupPathState.Unknown, "a resource string is not a proven COM file path", true);
        Command("", CleanupPathState.Unknown, "an empty registration has no file evidence");
        Command("%Empty%", CleanupPathState.Unknown, "empty expanded command is unknown");
        Command("\"C:\\Missing App\\open.exe\" \"%1\"", CleanupPathState.Missing, "argument placeholders must not hide a quoted missing target");
        Command("\"C:\\Program Files\\Live App\\server.exe\" \"%1\"", CleanupPathState.Exists, "argument placeholders must not hide an existing target");
        Expect(safety.InspectCommand(@"%Unresolved%\server.exe ""%1""").Path == @"%Unresolved%\server.exe", "an unresolved target keeps its text for display");
        var beforeNetwork = probes;
        Command(@"\\offline-host\share\server.exe", CleanupPathState.Unknown, "an offline share must not be called missing");
        Expect(probes == beforeNetwork, "network locations must not be probed during cleanup classification");

        Expect(safety.InspectDirectory(@"C:\Tools").State == CleanupPathState.Exists, "live PATH directory");
        Expect(safety.InspectDirectory("\"C:\\Tools\"").State == CleanupPathState.Exists, "balanced PATH directory quotes");
        Expect(safety.InspectDirectory("\"C:\\Missing").State == CleanupPathState.Unknown, "unmatched PATH quote must be retained");
        Expect(safety.InspectDirectory(@"C:\Missing").State == CleanupPathState.Missing, "missing absolute PATH directory");
        Expect(safety.InspectDirectory(@"%Unresolved%\bin").State == CleanupPathState.Unknown, "unknown PATH environment");
        Expect(safety.InspectDirectory(@".\bin").State == CleanupPathState.Unknown, "relative PATH must be retained");
        Expect(safety.InspectDirectory(@"C:\Denied\bin").State == CleanupPathState.Unknown, "inaccessible PATH must be retained");
        Expect(safety.IsWithinDirectory(@"C:\App\bin\plugin.dll", @"C:\App"), "actual descendant belongs to the app");
        Expect(safety.IsWithinDirectory(@"c:\APP\bin\plugin.dll", @"C:\App\"), "directory boundary is case insensitive and accepts trailing separators");
        Expect(!safety.IsWithinDirectory(@"C:\AppOther\plugin.dll", @"C:\App"), "sibling prefix must not be attributed to this app");
        Expect(!safety.IsWithinDirectory(@"C:\App\..\Other\plugin.dll", @"C:\App"), "parent traversal must be normalized before attribution");
        Expect(!safety.IsWithinDirectory(@"C:\App\plugin.dll", @"C:\"), "a drive root is not an app ownership boundary");
        Expect(!safety.IsWithinDirectory(@"relative\plugin.dll", @"relative"), "relative paths must not acquire ownership from the current directory");
        Expect(!safety.IsWithinDirectory(@"%Unresolved%\App\plugin.dll", @"%Unresolved%\App"), "unresolved variables cannot acquire app ownership");
        Expect(!safety.IsWithinDirectory("\"C:\\App\\plugin.dll", @"C:\App"), "unmatched path quote cannot acquire app ownership");

        const string scanned = "captured complete registration";
        var missing = safety.InspectCommand(@"C:\Missing\server.exe").State;
        Expect(RegistryCleanupSafety.EvidenceStillMatches(scanned, scanned, missing), "unchanged registration plus missing file is removable");
        files.Add(@"C:\Missing\server.exe");
        Expect(!RegistryCleanupSafety.EvidenceStillMatches(scanned, scanned, safety.InspectCommand(@"C:\Missing\server.exe").State), "a restored file must block deletion after scan");
        Expect(!RegistryCleanupSafety.EvidenceStillMatches(scanned, "new registration", missing), "changed registration must block stale cleanup");
        Expect(!RegistryCleanupSafety.EvidenceStillMatches(scanned, null, missing), "unreadable registration must block cleanup");
        Expect(!RegistryCleanupSafety.EvidenceStillMatches(null, null, missing), "missing capture evidence must block cleanup");
        Expect(!RegistryCleanupSafety.EvidenceStillMatches(scanned, scanned, CleanupPathState.Unknown), "unknown file state must block cleanup");
        Console.WriteLine($"PASS: registry safety ({assertions} pure fixture assertions; no registry or process operations)");
    }
}
