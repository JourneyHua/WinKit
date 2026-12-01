using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WinKit.Services;

// Only creates new files, directories, hard links and one junction inside this run's GUID fixture.
// Cleanup deletes only aged files/directories created by this fixture. No ACL changes, external processes, registry, recycle bin, or system restore operation.
internal static class FileSafetyFixtures
{
    internal static void Run(string root)
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        const string restoreJson = """{"points":[],"pointsError":null,"policyDisabled":null,"policyError":null,"configDisabled":null,"configError":null,"frequency":-1,"volume":"C:\\"}""";
        var restore = SystemRestoreService.LoadCore((_, _) => (0, restoreJson, null));
        Check(restore.Error is null && restore.PointsKnown && restore.Points.Count == 0
            && restore.PolicyKnown && restore.PolicyDisabled is null && restore.ConfigurationKnown
            && restore.ConfigurationDisabled is null && restore.VolumeProtectionEnabled is null,
            "Missing DisableSR is unconfigured, and an empty point list is not per-volume protection evidence");
        restore = SystemRestoreService.LoadCore((_, _) => (0,
            restoreJson.Replace("\"policyDisabled\":null", "\"policyDisabled\":\"invalid\""), null));
        Check(!restore.PolicyKnown && restore.PointsKnown && restore.ConfigurationKnown,
            "Malformed policy must preserve independently collected points and global configuration");
        restore = SystemRestoreService.LoadCore((_, _) => (0,
            restoreJson.Replace("\"pointsError\":null", "\"pointsError\":\"fixture denied\""), null));
        Check(!restore.PointsKnown && restore.PolicyKnown && restore.ConfigurationKnown && restore.Error!.Contains("fixture denied"),
            "A point-collection failure must not impersonate an empty, disabled system");
        restore = SystemRestoreService.LoadCore((_, _) => (1, restoreJson, "fixture process failed"));
        Check(!restore.PointsKnown && !restore.PolicyKnown && restore.Error!.Contains("fixture process failed"),
            "A failing process cannot claim successful restore evidence from leftover JSON");

        var left = Path.Combine(root, "coverage-left");
        var right = Path.Combine(root, "coverage-right");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);
        File.WriteAllText(Path.Combine(left, "same.bin"), "same");
        File.WriteAllText(Path.Combine(right, "same.bin"), "same");
        var diffService = new DiffService();
        var diff = diffService.CompareDetailed(left, right, compareHash: true);
        Check(diff.Complete && diff.LeftCoverage.Scanned == 1 && diff.RightCoverage.Scanned == 1
            && diff.LeftCoverage.Skipped == 0 && diff.LeftCoverage.Failed == 0,
            "A complete file comparison exposes scanned/skipped/failed coverage");
        var missing = diffService.CompareDetailed(Path.Combine(root, "missing-diff-root"), right);
        Check(!missing.Complete && missing.LeftCoverage.Failed == 1 && missing.Error is not null,
            "An unavailable selected root cannot produce a complete/equal comparison");

        var empty = Path.Combine(root, "cleanup-empty");
        Directory.CreateDirectory(empty);
        var target = new CleanupTargetItem { Paths = [empty] };
        var measurement = SystemCleanService.MeasureTarget(target, DateTime.MinValue);
        Check(measurement.Complete && measurement.Bytes == 0 && measurement.Count == 0,
            "A genuinely empty readable cleanup directory is a confirmed zero");
        var missingCleanup = SystemCleanService.MeasureTarget(new CleanupTargetItem
            { Paths = [Path.Combine(root, "absent-cache")] }, DateTime.MinValue);
        Check(missingCleanup.Complete && missingCleanup.MissingPaths.Count == 1 && missingCleanup.FailedPaths.Count == 0,
            "An optional absent cache is distinct from an unreadable cache");
        var invalid = SystemCleanService.MeasureTarget(new CleanupTargetItem { Paths = ["relative-cache"] }, DateTime.MinValue);
        Check(!invalid.Complete && invalid.FailedPaths.Single().Contains("relative-cache"),
            "An invalid cleanup scope retains its failed path instead of reporting zero");
        var unreadable = SystemCleanService.MeasureTarget(new CleanupTargetItem
            { Paths = [empty], FilePattern = "invalid\0pattern" }, DateTime.MinValue);
        target.ScanResult = unreadable;
        Check(!unreadable.Complete && unreadable.FailedPaths.Count == 1 && target.SizeText.Contains("未知")
            && target.CountText.Contains("未知") && target.ScanDetails.Contains(empty),
            "An enumeration failure displays unknown zero and keeps the exact path");
        var deep = Path.Combine(root, "cleanup-deep");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "readable.bin"), "counted");
        var child = deep;
        for (var level = 0; level < 18; level++) { child = Path.Combine(child, "d"); Directory.CreateDirectory(child); }
        File.WriteAllText(Path.Combine(child, "outside-depth.bin"), "not-counted");
        var partial = SystemCleanService.MeasureTarget(new CleanupTargetItem { Paths = [deep] }, DateTime.MinValue);
        var partialItem = new CleanupTargetItem { ScanResult = partial, SizeBytes = partial.Bytes, FileCount = partial.Count };
        Check(!partial.Complete && partial.Count == 1 && partial.SkippedPaths.Single().Contains("最大扫描深度")
            && partialItem.SizeText.Contains("至少") && partialItem.ScanStatusText.Contains("跳过 1"),
            "Depth-limited cleanup reports the readable lower bound and the omitted path");

        var cleanupRoot = Path.Combine(root, "cleanup-aged");
        var oldParent = Path.Combine(cleanupRoot, "old-parent");
        var oldLeaf = Path.Combine(oldParent, "old-leaf");
        var recentParent = Path.Combine(cleanupRoot, "recent-parent");
        var recentFileDir = Path.Combine(cleanupRoot, "recent-file");
        Directory.CreateDirectory(oldLeaf);
        Directory.CreateDirectory(recentParent);
        Directory.CreateDirectory(recentFileDir);
        var oldFile = Path.Combine(oldLeaf, "old.bin");
        File.WriteAllText(oldFile, "aged cleanup fixture");
        File.WriteAllText(Path.Combine(recentParent, "protected.bin"), "recent directory");
        File.WriteAllText(Path.Combine(recentFileDir, "recent.bin"), "recent file");
        var aged = DateTime.UtcNow.AddHours(-6);
        File.SetCreationTimeUtc(oldFile, aged);
        File.SetLastWriteTimeUtc(oldFile, aged);
        foreach (var directory in new[] { oldLeaf, oldParent, recentFileDir })
        {
            Directory.SetCreationTimeUtc(directory, aged);
            Directory.SetLastWriteTimeUtc(directory, aged);
        }
        var cleaned = new SystemCleanService().CleanTargetsAsync([new CleanupTargetItem { Paths = [cleanupRoot] }])
            .GetAwaiter().GetResult();
        Check(cleaned.DeletedFiles == 1 && !Directory.Exists(oldParent) && Directory.Exists(cleanupRoot),
            "A single cleanup removes its newly emptied old nested directories while preserving the cache root");
        Check(Directory.Exists(recentParent) && File.Exists(Path.Combine(recentParent, "protected.bin"))
            && Directory.Exists(recentFileDir) && File.Exists(Path.Combine(recentFileDir, "recent.bin")),
            "A recent directory and a recent file remain protected by the original traversal and file age gates");
        Check(new RestorePointItem { TypeCode = 7 }.TypeText == "系统自动创建"
            && new RestorePointItem { TypeCode = 6 }.TypeText == "还原前自动创建",
            "System-created restore points have readable type labels");

        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Physical-identity fixture requires Windows");
        var junction = Path.Combine(left, "linked");
        CreateJunction(junction, right);
        diff = diffService.CompareDetailed(left, right, compareHash: true);
        Check(!diff.Complete && diff.LeftCoverage.Skipped == 1 && diff.Entries.Any(row => row.Kind == DiffKind.Unknown)
            && diff.Error is not null && !DiffService.Summarize(diff.Entries, true).Contains("未发现差异"),
            "A skipped reparse directory cannot support a full-equality summary");
        var linkMeasurement = SystemCleanService.MeasureTarget(new CleanupTargetItem { Paths = [junction] }, DateTime.MinValue);
        Check(!linkMeasurement.Complete && linkMeasurement.SkippedPaths.Single().Contains(junction),
            "A linked cleanup root is excluded with an explicit coverage path");

        var copies = Path.Combine(root, "physical-copies");
        Directory.CreateDirectory(copies);
        var original = Path.Combine(copies, "a.bin");
        var copy = Path.Combine(copies, "b.bin");
        var alias = Path.Combine(copies, "z-alias.bin");
        File.WriteAllText(original, "physical duplicate fixture");
        File.WriteAllText(copy, "physical duplicate fixture");
        if (!CreateHardLink(alias, original, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var duplicateService = new DuplicateFinderService();
        var found = duplicateService.Find([copies], 1);
        var group = found.Groups.Single();
        var identity = DuplicateFinderService.ReadIdentity(original)!;
        Check(found.Error is null && group.Count == 2 && identity.Key == DuplicateFinderService.ReadIdentity(alias)?.Key
            && identity.LinkCount == 2 && group.WastedBytes == new FileInfo(copy).Length,
            "Hard-link aliases must count as one physical file and cannot inflate logical savings");
        Check(DuplicateFinderService.HashVerified(original, new FileInfo(original).Length,
                new DuplicateFinderService.FileIdentity("different-object", 1), default) is null
            && DuplicateFinderService.HashVerified(original, new FileInfo(original).Length, identity, default) is not null,
            "A path no longer matching the captured file identity must fail same-handle verification");
        var secondAlias = Path.Combine(copies, "zz-second-alias.bin");
        if (!CreateHardLink(secondAlias, copy, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        found = duplicateService.Find([copies], 1);
        Check(found.Groups.Single().Count == 2 && found.Groups.Single().WastedBytes == 0
            && found.Groups.Single().WastedText.Contains("逻辑估计"),
            "A redundant file with another hard link cannot be advertised as released bytes");
        var recycled = DuplicateFinderService.MoveToRecycleBin([copy], original, group.Size, group.Hash);
        Check(!DuplicateFinderService.CanAutomaticallyRecycle && !recycled.Ok && recycled.MovedPaths.Count == 0
            && recycled.Failures.Single().Contains("自动回收已关闭")
            && File.Exists(original) && File.Exists(copy) && File.ReadAllText(copy) == "physical duplicate fixture",
            "Even matching duplicate content must remain untouched when Shell cannot bind verified file identity");

        var raw = new byte[512];
        var lifetimeIds = new[] { 173, 177, 231, 233 };
        for (var index = 0; index < lifetimeIds.Length; index++)
        {
            var offset = 2 + index * 12;
            raw[offset] = (byte)lifetimeIds[index]; raw[offset + 3] = raw[offset + 4] = 90; raw[offset + 5] = 7;
        }
        var attributes = SmartAttributeService.Parse(raw, null);
        Check(attributes.Count == 4 && attributes.All(item => item.Level == "unknown" && item.Name.Contains("未映射")
                && item.RawText.Contains("厂商定义") && !item.RawText.Contains('%'))
            && new SmartDiskItem { Attributes = attributes }.SummaryText.Contains("4 条含义未映射"),
            "Unmapped vendor lifetime attributes must keep raw values and unknown semantics, never invented percentages");
        Console.WriteLine($"PASS: file result safety ({assertions} fixture assertions: R19–R24; no system operations)");
    }

    internal static void RemoveFixtureJunction(string root)
    {
        // Unlink only this fixture junction; recursive deletion can fail on it at Low integrity.
        if (RemoveDirectory(Path.Combine(root, "coverage-left", "linked"))) return;
        var error = Marshal.GetLastWin32Error();
        if (error is not (2 or 3)) throw new Win32Exception(error);
    }

    private static void CreateJunction(string path, string destination)
    {
        Directory.CreateDirectory(path);
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + Path.GetFullPath(destination));
        var print = Encoding.Unicode.GetBytes(Path.GetFullPath(destination));
        var buffer = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 0xA0000003);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), checked((ushort)(buffer.Length - 8)));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10, 2), checked((ushort)substitute.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12, 2), checked((ushort)(substitute.Length + 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14, 2), checked((ushort)print.Length));
        substitute.CopyTo(buffer, 16); print.CopyTo(buffer, 18 + substitute.Length);
        using var handle = CreateFile(path, 0x40000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length,
            IntPtr.Zero, 0, out _, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDirectory(string path);
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string existing, IntPtr attributes);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr attributes,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint control, byte[] input, int inputLength,
        IntPtr output, int outputLength, out int returned, IntPtr overlapped);
}
