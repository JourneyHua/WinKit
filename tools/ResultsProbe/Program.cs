using WinKit.Services;

RegistrySafetyFixtures.Run();

var service = new SystemCleanService();
var root = Path.Combine(AppContext.BaseDirectory, $"WinKit.ResultsProbe.{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
try
{
    for (var size = 1; size <= 350; size++)
        await File.WriteAllBytesAsync(Path.Combine(root, $"file-{size:D3}.dat"), new byte[size]);

    var topTen = await service.ScanLargeFilesAsync(root, minBytes: 1, maxResults: 10);
    Assert(topTen.Count == 10, $"expected 10 results, got {topTen.Count}");
    Assert(topTen.Select(file => file.SizeBytes).SequenceEqual(Enumerable.Range(341, 10).Reverse().Select(size => (long)size)),
        "Top-K should return descending sizes 350 through 341");

    var capped = await service.ScanLargeFilesAsync(root, minBytes: 1, maxResults: 500);
    Assert(capped.Count == SystemCleanService.MaxLargeFileResults, $"expected cap 300, got {capped.Count}");
    Assert(capped[0].SizeBytes == 350 && capped[^1].SizeBytes == 51, "cap should retain the largest 300 files");

    var zero = await service.ScanLargeFilesAsync(root, minBytes: 1, maxResults: 0);
    Assert(zero.Count == 0, "zero result limit should return no entries");

    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var cancellationObserved = false;
    try
    {
        await service.ScanLargeFilesAsync(root, minBytes: 1, cancellationToken: cancelled.Token);
    }
    catch (OperationCanceledException)
    {
        cancellationObserved = true;
    }
    Assert(cancellationObserved, "pre-cancelled scan should throw OperationCanceledException");

    var left = Path.Combine(root, "left.dat");
    var right = Path.Combine(root, "right.dat");
    await File.WriteAllTextAsync(left, "same-size-A");
    await File.WriteAllTextAsync(right, "same-size-B");
    var stamp = DateTime.Now.AddMinutes(-1);
    File.SetLastWriteTime(left, stamp);
    File.SetLastWriteTime(right, stamp);
    var diff = new DiffService();
    var unequal = diff.Compare(left, right, compareHash: true);
    Assert(unequal.Error is null && unequal.Entries.Single().Kind == DiffKind.ContentDiffers,
        "hash comparison must detect same-size/same-time content differences");
    using (var leftLock = new FileStream(left, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    using (var rightLock = new FileStream(right, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var unreadable = diff.Compare(left, right, compareHash: true);
        Assert(unreadable.Entries.Single().Kind == DiffKind.Unreadable && unreadable.Error is not null,
            "two unreadable hashes must not compare equal or pretend to differ");
        var unreadableSummary = DiffService.Summarize(unreadable.Entries, compareHash: true);
        Assert(unreadableSummary.Contains("未能比较") && !unreadableSummary.Contains("未发现差异"),
            "unreadable summary must not claim equality");
    }
    Assert(diff.Compare(left, right, token: cancelled.Token).Error == "已取消对比",
        "single-file comparison must observe cancellation");
    var hashCancelled = false;
    try { DiffService.HashFile(left, cancelled.Token); }
    catch (OperationCanceledException) { hashCancelled = true; }
    Assert(hashCancelled, "hash helper must propagate cancellation");

    var duplicates = Path.Combine(root, "duplicates");
    Directory.CreateDirectory(duplicates);
    await File.WriteAllTextAsync(Path.Combine(duplicates, "a.dat"), "identical fixture");
    await File.WriteAllTextAsync(Path.Combine(duplicates, "b.dat"), "identical fixture");
    var duplicateResult = new DuplicateFinderService().Find([duplicates], minSize: 1);
    Assert(duplicateResult.Error is null && duplicateResult.Groups.Single().Count == 2,
        "stable equal files must remain discoverable");

    var data = new byte[512];
    data[2] = 5;
    data[5] = data[6] = 100;
    data[7] = 1;
    // Offset 362 is the first byte after the 30 attribute slots, not a 31st attribute.
    data[362] = 197;
    data[365] = 1;
    var attributes = SmartAttributeService.Parse(data, null);
    Assert(attributes.Count == 1 && attributes[0].Id == 5 && attributes[0].Level == "warn",
        "SMART parser must ignore vendor/status bytes after the 30 ATA attribute slots");
    Assert(SmartAttributeService.MatchInstance(@"SCSI\DISK\ABC", [@"SCSI\DISK\ABCD_0"]) is null,
        "PNP prefixes must not match another disk");
    Assert(SmartAttributeService.MatchInstance(@"SCSI\DISK\ABC", [@"SCSI\DISK\ABC_0"]) is not null,
        "exact PNP identity with numeric WMI suffix must match");
    Assert(SmartAttributeService.MatchInstance(@"SCSI\DISK\ABC", [@"SCSI\DISK\ABC_0", @"SCSI\DISK\ABC_1"]) is null,
        "ambiguous WMI identities must remain unavailable");
    Assert(new DiskHealthItem { HealthText = "3" }.Level == "unknown",
        "unknown disk health must not be shown as normal");
    Assert(new DiskHealthItem { HealthText = "1" }.Level == "warn",
        "numeric warning status must be recognized");
    Assert(new DiskHealthItem { ReadErrors = 0 }.ErrorText == "0 / —",
        "missing write errors must not be invented as zero");
    Assert(new DiskHealthItem { Wear = 255 }.Level == "unknown",
        "out-of-range wear must not become a failure prediction");

    FileSafetyFixtures.Run(root);
    Console.WriteLine("PASS: Top-K/cap/cancel, content hashes/read failures, duplicate stability, SMART bounds/identity/unknown metrics");
}
finally
{
    try
    {
        FileSafetyFixtures.RemoveFixtureJunction(root);
        Directory.Delete(root, recursive: true);
    }
    catch (Exception ex) { Console.Error.WriteLine($"WARN fixture cleanup failed {root}: {ex.Message}"); }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
