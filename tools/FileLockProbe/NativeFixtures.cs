using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WinKit.Services;

internal static class NativeFixtures
{
    public static void Run()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native fixtures require Windows.");
        var temporaryRoot = Path.Combine(FindRepository(), "tools", "FileLockProbe", ".temp");
        if (Directory.Exists(temporaryRoot) && (File.GetAttributes(temporaryRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Native fixture base must not be a reparse point.");
        Directory.CreateDirectory(temporaryRoot);
        var fixtureRoot = Path.Combine(temporaryRoot, "native-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(fixtureRoot) || File.Exists(fixtureRoot)) throw new IOException("Fixture path already exists.");
        Directory.CreateDirectory(fixtureRoot);
        Console.WriteLine("Native fixture root: " + fixtureRoot);
        var passed = 0;
        try
        {
            Case("ordinary recursive delete", () => TestRecursive(fixtureRoot));
            Case("sharing conflict reports partial failure", () => TestSharing(fixtureRoot));
            Case("junction target remains outside selected scope", () => TestJunction(fixtureRoot));
            Case("replacement file identity rejects stale confirmation", () => TestReplacement(fixtureRoot));
            Case("cancellation preserves remaining fixture items", () => TestCancellation(fixtureRoot));
            Case("current object cannot move after final validation", () => TestPinnedRename(fixtureRoot, "object"));
            Case("parent directory cannot move after final validation", () => TestPinnedRename(fixtureRoot, "parent"));
            Case("ancestor cannot rename after final validation", () => TestPinnedRename(fixtureRoot, "ancestor"));
            Console.WriteLine($"PASS: {passed} native file-operation fixture cases");
        }
        finally { RemoveOwned(fixtureRoot, fixtureRoot); Console.WriteLine("Native fixture cleanup complete: " + fixtureRoot); }
        void Case(string name, Action test) { test(); passed++; Console.WriteLine("PASS native: " + name); }
    }

    private static FileOperationService Operations(Action<string>? callback = null)
        => new(new PhysicalFileOperationFileSystem(callback), protectedTrees: [], protectedContainers: [], selfPath: null);

    private static void TestRecursive(string owner)
    {
        var root = Path.Combine(owner, "recursive", "selected");
        Directory.CreateDirectory(Path.Combine(root, "nested", "empty"));
        File.WriteAllText(Path.Combine(root, "nested", "item.txt"), "fixture payload");
        var service = Operations(); var preview = service.Inspect(root);
        Check(preview.IsComplete && preview.CanMutate && preview.Entries.Count == 4, "native recursive preview must include every fixture entry");
        var result = service.Delete(preview);
        Check(result.Completed && !Directory.Exists(root), "native recursive delete must remove only the selected fixture tree");
    }

    private static void TestSharing(string owner)
    {
        var root = Path.Combine(owner, "sharing", "selected"); Directory.CreateDirectory(root);
        var file = Path.Combine(root, "locked.txt"); File.WriteAllText(file, "sharing fixture");
        var service = Operations(); var preview = service.Inspect(root);
        using var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = service.Delete(preview);
        Check(!result.Completed && result.Failures.Any(item => SamePath(item.Path, file)), "sharing conflict must identify its failed file");
        Check(result.UnremovedPaths.Any(path => SamePath(path, file)) && result.UnremovedPaths.Any(path => SamePath(path, root)),
            "sharing conflict must retain and report the file and nonempty directory");
    }

    private static void TestJunction(string owner)
    {
        var caseRoot = Path.Combine(owner, "junction");
        var selected = Path.Combine(caseRoot, "selected"); var outside = Path.Combine(caseRoot, "outside");
        Directory.CreateDirectory(selected); Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.txt"); File.WriteAllText(sentinel, "outside junction sentinel");
        File.WriteAllText(Path.Combine(selected, "ordinary.txt"), "inside fixture");
        CreateJunction(Path.Combine(selected, "link"), outside);
        var service = Operations(); var preview = service.Inspect(selected);
        Check(preview.CanMutate && preview.Entries.Count == 3 && preview.ReparsePointCount == 1,
            "native junction preview must include the link node and exclude its target descendants");
        Check(!preview.Entries.Any(entry => SamePath(entry.Path, sentinel)), "outside target must not enter the confirmed scope");
        var result = service.Delete(preview);
        Check(result.Completed && !Directory.Exists(selected), "selected fixture tree and junction node must be removed");
        Check(File.ReadAllText(sentinel) == "outside junction sentinel", "junction target sentinel must remain unchanged");
    }

    private static void TestReplacement(string owner)
    {
        var caseRoot = Path.Combine(owner, "replacement"); Directory.CreateDirectory(caseRoot);
        var file = Path.Combine(caseRoot, "selected.txt"); var retained = Path.Combine(caseRoot, "retained-original.txt");
        File.WriteAllText(file, "original fixture"); var service = Operations(); var preview = service.Inspect(file);
        File.Move(file, retained); File.WriteAllText(file, "replacement fixture");
        Check(!service.MatchesCurrent(preview), "a replacement native file must invalidate the captured identity");
        var result = service.Delete(preview);
        Check(!result.Completed && File.ReadAllText(file) == "replacement fixture" && File.ReadAllText(retained) == "original fixture",
            "stale confirmation must preserve both original and replacement fixture objects");
    }

    private static void TestCancellation(string owner)
    {
        var root = Path.Combine(owner, "cancellation", "selected"); Directory.CreateDirectory(root);
        var first = Path.Combine(root, "a.txt"); var remaining = Path.Combine(root, "z.txt");
        File.WriteAllText(first, "first fixture"); File.WriteAllText(remaining, "remaining fixture");
        using var cancellation = new CancellationTokenSource(); var callbackCount = 0;
        var service = Operations(path => { if (!SamePath(path, first)) return; callbackCount++; cancellation.Cancel(); });
        var result = service.Delete(service.Inspect(root), cancellation.Token);
        Check(callbackCount == 1 && result.Cancelled && !result.Completed, "native cancellation must stop the remaining item loop");
        Check(!File.Exists(first) && File.ReadAllText(remaining) == "remaining fixture" && Directory.Exists(root),
            "cancellation must report partial completion and preserve unprocessed items");
        Check(result.UnremovedPaths.Any(path => SamePath(path, remaining)), "cancelled native result must list the remaining item");
    }

    private static void TestPinnedRename(string owner, string kind)
    {
        var caseRoot = Path.Combine(owner, "rename-" + kind); var ancestor = Path.Combine(caseRoot, "ancestor");
        var selected = Path.Combine(ancestor, "selected"); var parent = Path.Combine(selected, "parent");
        var outside = Path.Combine(caseRoot, "outside"); Directory.CreateDirectory(parent); Directory.CreateDirectory(outside);
        var file = Path.Combine(parent, "victim.txt"); var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(file, "selected fixture victim"); File.WriteAllText(sentinel, "outside rename sentinel");
        var destination = Path.Combine(outside, "moved-" + kind); var attempted = 0; var blockedError = 0; var moved = false;
        var service = Operations(path =>
        {
            if (!SamePath(path, file)) return;
            attempted++;
            try
            {
                if (kind == "object") File.Move(file, destination);
                else Directory.Move(kind == "parent" ? parent : ancestor, destination);
                moved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { blockedError = ex.HResult & 0xFFFF; }
        });
        var result = service.Delete(service.Inspect(selected));
        Check(attempted == 1 && !moved && blockedError is 5 or 32 or 33,
            $"{kind} rename must fail once under the production handle pins (Win32 error {blockedError})");
        Check(!File.Exists(destination) && !Directory.Exists(destination), "rename destination outside selection must never be created");
        Check(result.Completed && !Directory.Exists(selected), "delete must complete at the original confirmed fixture scope");
        Check(File.ReadAllText(sentinel) == "outside rename sentinel", "outside sentinel must remain unchanged after the rename attempt");
        Console.WriteLine($"  {kind} rename blocked with Win32 error {blockedError}");
    }

    private static string FindRepository()
    {
        for (var directory = new DirectoryInfo(Environment.CurrentDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "tools", "FileLockProbe", "FileLockProbe.csproj"))) return directory.FullName;
        throw new DirectoryNotFoundException("Run the probe from the WinKit repository root or one of its descendants.");
    }

    private static void RemoveOwned(string path, string owner)
    {
        var full = Path.GetFullPath(path); var root = Path.GetFullPath(owner);
        if (!SamePath(full, root) && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cleanup path escaped its unique native fixture.");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(full); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & FileAttributes.Directory) == 0) { File.Delete(full); return; }
        if ((attributes & FileAttributes.ReparsePoint) == 0)
            foreach (var child in Directory.EnumerateFileSystemEntries(full)) RemoveOwned(child, root);
        Directory.Delete(full, recursive: false);
    }

    private static bool SamePath(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("FAIL native: " + message); }

    private static void CreateJunction(string link, string target)
    {
        Directory.CreateDirectory(link);
        var substitute = Encoding.Unicode.GetBytes(string.Concat((char)92, "??", (char)92, Path.GetFullPath(target)));
        var print = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        var buffer = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0);
        BitConverter.GetBytes(checked((ushort)(buffer.Length - 8))).CopyTo(buffer, 4);
        BitConverter.GetBytes(checked((ushort)substitute.Length)).CopyTo(buffer, 10);
        BitConverter.GetBytes(checked((ushort)(substitute.Length + 2))).CopyTo(buffer, 12);
        BitConverter.GetBytes(checked((ushort)print.Length)).CopyTo(buffer, 14);
        substitute.CopyTo(buffer, 16); print.CopyTo(buffer, 16 + substitute.Length + 2);
        using var handle = CreateFile(link, 0x40000000, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the fixture junction node.");
        if (!DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create the fixture junction.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, byte[] input, int inputSize, IntPtr output, int outputSize, out uint bytesReturned, IntPtr overlapped);
}
