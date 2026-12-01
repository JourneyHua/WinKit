using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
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
        void CheckAccess(string name, RawSecurityDescriptor before, RawSecurityDescriptor after)
        {
            var unchanged = SameAccess(before, after);
            if (!unchanged || before.GetSddlForm(AccessSections) != after.GetSddlForm(AccessSections))
                PrintAccessDifference(name, before, after);
            Check(name, unchanged);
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
            Console.WriteLine($"RECOVERY ENV OS={Environment.OSVersion}; runtime={Environment.Version}; " +
                $"elevated={new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)}");
            Console.WriteLine("RECOVERY PARENT " + new RawSecurityDescriptor(new DirectoryInfo(root)
                .GetAccessControl(AccessSections).GetSecurityDescriptorBinaryForm(), 0).GetSddlForm(AccessSections));
            var target = Path.Combine(root, "restore.txt");
            File.WriteAllText(target, "original");
            var snapshot = Snapshot(target, "complete restored data");
            var beforeAdsAcl = ReadAccess(target);
            File.WriteAllText(target + ":evidence", "retain-current-ADS");
            var afterAdsAcl = ReadAccess(target);
            PrintAccessDifference("ADS fixture setup (before restore)", beforeAdsAcl, afterAdsAcl);
            // Normalize only this GUID-owned success fixture, never the restore target in production.
            var modernDescriptor = new RawSecurityDescriptor(afterAdsAcl.GetSddlForm(AccessSections));
            modernDescriptor.SetFlags(modernDescriptor.ControlFlags | ControlFlags.DiscretionaryAclAutoInherited);
            var modernBytes = new byte[modernDescriptor.BinaryLength];
            modernDescriptor.GetBinaryForm(modernBytes, 0);
            var modernSecurity = new FileSecurity();
            modernSecurity.SetSecurityDescriptorBinaryForm(modernBytes, AccessControlSections.Access);
            new FileInfo(target).SetAccessControl(modernSecurity);
            var acl = ReadAccess(target);
            Check("modern inherited ACL fixture is normalized without changing permissions",
                acl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclAutoInherited) &&
                !acl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) &&
                acl.DiscretionaryAcl!.Cast<GenericAce>().Any(ace => ace.IsInherited) && SameAccess(afterAdsAcl, acl));
            var created = File.GetCreationTimeUtc(target);
            SnapshotEngine.RestoreFile(snapshot);
            Check("atomic replacement restores complete unnamed stream", File.ReadAllText(target) == "complete restored data");
            CheckAccess("replacement preserves existing ACL", acl, ReadAccess(target));
            Check("replacement preserves creation time", File.GetCreationTimeUtc(target) == created);
            Check("replacement retains existing ADS outside snapshot scope", File.ReadAllText(target + ":evidence") == "retain-current-ADS");
            var protectedTarget = Path.Combine(root, "protected-acl.txt");
            File.WriteAllText(protectedTarget, "protected original");
            var protectedSecurity = new FileInfo(protectedTarget).GetAccessControl(AccessSections);
            protectedSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            protectedSecurity.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
                FileSystemRights.ReadAttributes, AccessControlType.Allow));
            new FileInfo(protectedTarget).SetAccessControl(protectedSecurity);
            var protectedAcl = ReadAccess(protectedTarget);
            Check("protected ACL fixture differs from inherited staging permissions",
                protectedAcl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) &&
                protectedAcl.DiscretionaryAcl is not null && protectedAcl.DiscretionaryAcl.Cast<GenericAce>()
                    .OfType<CommonAce>().Any(ace => !ace.IsInherited && ace.AceQualifier == AceQualifier.AccessAllowed &&
                        ace.SecurityIdentifier.IsWellKnown(WellKnownSidType.LocalServiceSid) &&
                        (ace.AccessMask & (int)FileSystemRights.ReadAttributes) != 0) &&
                DaclBytes(acl.DiscretionaryAcl) != DaclBytes(protectedAcl.DiscretionaryAcl));
            SnapshotEngine.RestoreFile(Snapshot(protectedTarget, "protected restored"));
            Check("protected ACL replacement restores content", File.ReadAllText(protectedTarget) == "protected restored");
            CheckAccess("replacement preserves protected DACL, explicit ACE, owner and group", protectedAcl, ReadAccess(protectedTarget));

            var legacyParent = Path.Combine(root, "legacy-parent");
            Directory.CreateDirectory(legacyParent);
            var parentDescriptor = new RawSecurityDescriptor(new DirectoryInfo(legacyParent)
                .GetAccessControl(AccessSections).GetSecurityDescriptorBinaryForm(), 0);
            parentDescriptor.SetFlags(parentDescriptor.ControlFlags & ~ControlFlags.DiscretionaryAclAutoInherited);
            var parentBytes = new byte[parentDescriptor.BinaryLength];
            parentDescriptor.GetBinaryForm(parentBytes, 0);
            if (!SetFileSecurity(legacyParent, 4, parentBytes)) throw new Win32Exception(Marshal.GetLastWin32Error());
            Console.WriteLine("LEGACY PARENT " + new RawSecurityDescriptor(new DirectoryInfo(legacyParent)
                .GetAccessControl(AccessSections).GetSecurityDescriptorBinaryForm(), 0).GetSddlForm(AccessSections));
            var legacyTarget = Path.Combine(legacyParent, "legacy-acl.txt");
            File.WriteAllText(legacyTarget, "legacy original");
            File.WriteAllText(legacyTarget + ":evidence", "legacy retained ADS");
            var legacyDescriptor = ReadAccess(legacyTarget);
            legacyDescriptor.SetFlags(legacyDescriptor.ControlFlags & ~ControlFlags.DiscretionaryAclAutoInherited);
            var legacyBytes = new byte[legacyDescriptor.BinaryLength];
            legacyDescriptor.GetBinaryForm(legacyBytes, 0);
            if (!SetFileSecurity(legacyTarget, 4, legacyBytes)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var legacyAcl = ReadAccess(legacyTarget);
            Console.WriteLine("LEGACY FIXTURE " + legacyAcl.GetSddlForm(AccessSections));
            Check("legacy ACL fixture has unprotected inherited ACEs without AutoInherited",
                !legacyAcl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) &&
                !legacyAcl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclAutoInherited) &&
                legacyAcl.DiscretionaryAcl!.Cast<GenericAce>().Any(ace => ace.IsInherited));
            var legacyContents = File.ReadAllBytes(legacyTarget);
            var legacyAds = File.ReadAllBytes(legacyTarget + ":evidence");
            var legacyCreated = File.GetCreationTimeUtc(legacyTarget);
            IOException? legacyRefusal = null;
            try { SnapshotEngine.RestoreFile(Snapshot(legacyTarget, "must not replace legacy")); }
            catch (IOException ex) { legacyRefusal = ex; }
            Check("legacy unprotected ACL is explicitly refused before replacement",
                legacyRefusal?.Message.Contains("AutoInherited", StringComparison.Ordinal) == true);
            Console.WriteLine("LEGACY REFUSAL " + legacyRefusal?.Message);
            var legacyAfter = ReadAccess(legacyTarget);
            CheckAccess("legacy refusal preserves owner, group and every ACE", legacyAcl, legacyAfter);
            Check("legacy refusal preserves complete SDDL and every control flag including AutoInherited",
                legacyAcl.ControlFlags == legacyAfter.ControlFlags &&
                legacyAcl.GetSddlForm(AccessSections) == legacyAfter.GetSddlForm(AccessSections));
            Check("legacy refusal preserves original unnamed stream",
                legacyContents.SequenceEqual(File.ReadAllBytes(legacyTarget)));
            Check("legacy refusal preserves existing ADS",
                legacyAds.SequenceEqual(File.ReadAllBytes(legacyTarget + ":evidence")));
            Check("legacy refusal preserves creation time", File.GetCreationTimeUtc(legacyTarget) == legacyCreated);
            Check("legacy refusal creates no staging residue",
                Directory.GetFiles(legacyParent, ".winkit-restore-*.tmp").Length == 0);

            var descriptor = new RawSecurityDescriptor("O:SYG:BAD:AI(A;;FR;;;SY)(A;;FW;;;BA)");
            var inheritedMetadata = new RawSecurityDescriptor(descriptor.GetSddlForm(AccessSections));
            inheritedMetadata.SetFlags(inheritedMetadata.ControlFlags ^ ControlFlags.DiscretionaryAclAutoInherited);
            Check("ACL comparison recognizes AutoInherited-only metadata difference",
                descriptor.GetSddlForm(AccessControlSections.Access) != inheritedMetadata.GetSddlForm(AccessControlSections.Access) &&
                SameAccess(descriptor, inheritedMetadata));
            foreach (var (name, sddl) in new[]
            {
                ("owner", "O:BAG:BAD:AI(A;;FR;;;SY)(A;;FW;;;BA)"),
                ("group", "O:SYG:SYD:AI(A;;FR;;;SY)(A;;FW;;;BA)"),
                ("ACE access mask", "O:SYG:BAD:AI(A;;FW;;;SY)(A;;FW;;;BA)"),
                ("ACE identity", "O:SYG:BAD:AI(A;;FR;;;WD)(A;;FW;;;BA)"),
                ("ACE type", "O:SYG:BAD:AI(D;;FR;;;SY)(A;;FW;;;BA)"),
                ("ACE order", "O:SYG:BAD:AI(A;;FW;;;BA)(A;;FR;;;SY)"),
                ("ACE inheritance flags", "O:SYG:BAD:AI(A;ID;FR;;;SY)(A;;FW;;;BA)"),
                ("DACL protection", "O:SYG:BAD:PAI(A;;FR;;;SY)(A;;FW;;;BA)"),
                ("auto-inherit request", "O:SYG:BAD:ARAI(A;;FR;;;SY)(A;;FW;;;BA)"),
            })
                Check("ACL comparison rejects changed " + name, !SameAccess(descriptor, new RawSecurityDescriptor(sddl)));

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

    private const AccessControlSections AccessSections =
        AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group;

    private static RawSecurityDescriptor ReadAccess(string path) =>
        new(new FileInfo(path).GetAccessControl(AccessSections).GetSecurityDescriptorBinaryForm(), 0);

    // Compare every ACE byte (including order, masks, inheritance and object GUIDs),
    // owner/group and every control bit except the auto-inheritance bookkeeping bit.
    // In particular, DACL presence, protection and auto-inherit requests are not ignored.
    private static bool SameAccess(RawSecurityDescriptor before, RawSecurityDescriptor after) =>
        Equals(before.Owner, after.Owner) && Equals(before.Group, after.Group) &&
        (before.ControlFlags & ~ControlFlags.DiscretionaryAclAutoInherited) ==
        (after.ControlFlags & ~ControlFlags.DiscretionaryAclAutoInherited) &&
        DaclBytes(before.DiscretionaryAcl) == DaclBytes(after.DiscretionaryAcl);

    private static string DaclBytes(RawAcl? acl)
    {
        if (acl is null) return "<null>";
        var bytes = new byte[acl.BinaryLength];
        acl.GetBinaryForm(bytes, 0);
        return Convert.ToHexString(bytes);
    }

    private static void PrintAccessDifference(string name, RawSecurityDescriptor before, RawSecurityDescriptor after)
    {
        Console.WriteLine($"ACL DIFF {name}: unchanged access={SameAccess(before, after)}; " +
            $"legacy Access SDDL equal={before.GetSddlForm(AccessControlSections.Access) == after.GetSddlForm(AccessControlSections.Access)}");
        Console.WriteLine($"  before SDDL: {before.GetSddlForm(AccessSections)}");
        Console.WriteLine($"  after  SDDL: {after.GetSddlForm(AccessSections)}");
        Console.WriteLine($"  owner: {before.Owner} -> {after.Owner}; group: {before.Group} -> {after.Group}");
        Console.WriteLine($"  flags: {before.ControlFlags} -> {after.ControlFlags}; changed: {before.ControlFlags ^ after.ControlFlags}");
        Console.WriteLine($"  DACL bytes equal: {DaclBytes(before.DiscretionaryAcl) == DaclBytes(after.DiscretionaryAcl)}");
        var count = Math.Max(before.DiscretionaryAcl?.Count ?? 0, after.DiscretionaryAcl?.Count ?? 0);
        for (var i = 0; i < count; i++)
        {
            string AceBytes(RawAcl? acl)
            {
                if (acl is null || i >= acl.Count) return "<absent>";
                var bytes = new byte[acl[i].BinaryLength];
                acl[i].GetBinaryForm(bytes, 0);
                return Convert.ToHexString(bytes);
            }
            Console.WriteLine($"  ACE[{i}]: {AceBytes(before.DiscretionaryAcl)} -> {AceBytes(after.DiscretionaryAcl)}");
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "SetFileSecurityW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileSecurity(string path, uint information, byte[] descriptor);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);
}
