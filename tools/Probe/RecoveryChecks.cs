using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using WinKit.Core;

namespace WinKitProbe;

internal static class RecoveryChecks
{
    public static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinKit-Recovery-" + Guid.NewGuid().ToString("N"));
        var failed = 0;
        var passed = 0;
        void Check(string name, bool value)
        {
            Console.WriteLine($"{(value ? "PASS" : "FAIL")} {name}");
            if (value) passed++; else failed++;
        }
        bool Refused(Action action)
        {
            try { action(); return false; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
        SnapshotFile Snapshot(string path, string contents) => new()
        { Path = path, Existed = true, Base64Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(contents)) };
        try
        {
            Directory.CreateDirectory(root);
            var target = Path.Combine(root, "restore.txt");
            File.WriteAllText(target, "original");
            var snapshot = Snapshot(target, "complete restored data");
            var created = File.GetCreationTimeUtc(target);
            var acl = new FileInfo(target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            File.WriteAllText(target + ":evidence", "retain-current-ADS");
            SnapshotEngine.RestoreFile(snapshot);
            Check("atomic replacement restores complete unnamed stream", File.ReadAllText(target) == "complete restored data");
            Check("replacement preserves existing ACL", new FileInfo(target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) == acl);
            Check("replacement preserves creation time", File.GetCreationTimeUtc(target) == created);
            Check("replacement retains existing ADS outside snapshot scope", File.ReadAllText(target + ":evidence") == "retain-current-ADS");
            using (var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check("sharing failure leaves complete target untouched", Refused(() => SnapshotEngine.RestoreFile(Snapshot(target, "must not appear"))) && File.ReadAllText(target) == "complete restored data");
            Check("failed replacement removes its staging file", Directory.GetFiles(root, ".winkit-restore-*.tmp").Length == 0);
            var absent = Path.Combine(root, "new-parent", "new.txt");
            SnapshotEngine.RestoreFile(Snapshot(absent, "new complete data"));
            Check("missing target is atomically created in its own directory", File.ReadAllText(absent) == "new complete data");
            var invalid = Snapshot(target, "bad"); invalid.Base64Data = "not base64";
            try { SnapshotEngine.RestoreFile(invalid); Check("invalid payload is rejected before touching target", false); }
            catch (FormatException) { Check("invalid payload is rejected before touching target", File.ReadAllText(target) == "complete restored data"); }
            File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
            try { Check("read-only target is refused without changing attributes", Refused(() => SnapshotEngine.RestoreFile(snapshot)) && (File.GetAttributes(target) & FileAttributes.ReadOnly) != 0); }
            finally { File.SetAttributes(target, FileAttributes.Normal); }
            var linked = Path.Combine(root, "hardlink.txt");
            if (!CreateHardLink(linked, target, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            Check("multiple hard links are refused without splitting their identity", Refused(() => SnapshotEngine.RestoreFile(Snapshot(linked, "must not replace"))) && File.ReadAllText(target) == File.ReadAllText(linked));
            File.Delete(linked);
            Check("named-stream restoration is refused", Refused(() => SnapshotEngine.RestoreFile(Snapshot(target + ":evidence", "overwrite ADS"))) && File.ReadAllText(target + ":evidence") == "retain-current-ADS");
            Check("directories are never treated as regular restore files", Refused(() => SnapshotEngine.RestoreFile(Snapshot(root, "invalid"))));
            var fresh = new ChangeJournal(Path.Combine(root, "not-created"));
            Check("missing backup directory is empty with no read error", fresh.ListBackupsWithStatus() is { Files.Count: 0, Errors.Count: 0 });
            var storageFile = Path.Combine(root, "not-a-directory"); File.WriteAllText(storageFile, "fixture");
            var unavailable = new ChangeJournal(storageFile);
            Check("backup directory I/O failure is distinct from empty", unavailable.ListBackupsWithStatus() is { Files.Count: 0, Errors.Count: > 0 });
            Check("legacy backup API cannot hide directory failure", Refused(() => unavailable.ListBackups()));
            var backups = Path.Combine(root, "backups"); Directory.CreateDirectory(backups);
            File.WriteAllText(Path.Combine(backups, "valid.json"), "{}");
            File.WriteAllText(Path.Combine(backups, "malformed.json"), "{");
            File.WriteAllText(Path.Combine(backups, "uncommitted.json.pending"), "{}");
            var listing = new ChangeJournal(backups).ListBackupsWithStatus();
            Check("enumeration retains files for per-record diagnosis and excludes pending data", listing.Files.Count == 2 && listing.Errors.Count == 0 && listing.Files.All(f => f.Extension == ".json"));
            Check("successful and failed restores leave no staging residue", Directory.GetFiles(root, ".winkit-restore-*.tmp", SearchOption.AllDirectories).Length == 0);
        }
        catch (Exception ex) { failed++; Console.Error.WriteLine(ex); }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception ex) { failed++; Console.Error.WriteLine("Fixture cleanup failed: " + ex.Message); }
        }
        Console.WriteLine($"Recovery checks: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);
}
