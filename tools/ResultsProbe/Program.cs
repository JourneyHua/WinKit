using WinKit.Services;

var assertions = 0;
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
    await File.WriteAllTextAsync(right, "same-size-A");
    File.SetLastWriteTime(right, stamp.AddHours(1));
    var sameContent = diff.Compare(left, right, compareHash: true);
    Assert(sameContent.Error is null && sameContent.Entries.Single().Kind == DiffKind.Same
        && sameContent.Entries.Single().Detail.Contains("时间不同"),
        "equal content with a different timestamp must remain hideable as Same");
    Assert(new DiffEntry { LeftSize = 0 }.LeftSizeText == "0 B"
        && new DiffEntry().LeftSizeText == "—", "empty files and missing sides must have distinct size labels");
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

    Assert(new DuplicateFinderService().Find([duplicates]).Groups.Count == 0,
        "the default duplicate minimum must be 1 MB");
    var hiddenChild = Path.Combine(duplicates, "hidden-child");
    Directory.CreateDirectory(hiddenChild);
    await File.WriteAllTextAsync(Path.Combine(hiddenChild, "hidden.dat"), "identical fixture");
    File.SetAttributes(duplicates, FileAttributes.Directory | FileAttributes.Hidden);
    File.SetAttributes(hiddenChild, FileAttributes.Directory | FileAttributes.Hidden);
    try
    {
        var covered = new DuplicateFinderService().Find([duplicates], minSize: 1);
        Assert(covered.Error is null && covered.Warning is not null && covered.SkippedItems == 1
            && covered.ScannedFiles == 2 && covered.Groups.Single().Count == 2,
            "an explicitly selected hidden root must scan while omitted descendants produce a warning and coverage");
        var partial = new DuplicateFinderService().Find([duplicates, Path.Combine(root, "missing-root")], minSize: 1);
        Assert(partial.Error is null && partial.Warning is not null && partial.FailedItems == 1
            && partial.Groups.Count == 1 && partial.CoverageText.Contains("未能读取 1"),
            "one unreadable root must preserve successful duplicate groups and report incomplete coverage as a warning");
    }
    finally
    {
        File.SetAttributes(hiddenChild, FileAttributes.Directory);
        File.SetAttributes(duplicates, FileAttributes.Directory);
    }
    var emptyCopies = Path.Combine(root, "empty-copies");
    Directory.CreateDirectory(emptyCopies);
    await File.WriteAllBytesAsync(Path.Combine(emptyCopies, "a.dat"), []);
    await File.WriteAllBytesAsync(Path.Combine(emptyCopies, "b.dat"), []);
    Assert(new DuplicateFinderService().Find([emptyCopies], minSize: 0).Groups.Count == 0,
        "a caller-supplied zero minimum must still exclude empty files");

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

    const string pnp = @"SCSI\DISK\ABC";
    object[] devices = [new { index = 0, model = "ATA fixture", serial = "SER-0", pnp }];
    object[] raw = [new { inst = pnp + "_0", bytes = Convert.ToBase64String(data) }];
    string Snapshot(object[] status, object[]? rawRows = null, object[]? deviceRows = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { disks = new[] { new { name = "fixture", serial = "SER-0" } },
            devices = deviceRows ?? devices, smart = status, data = rawRows ?? raw, thresholds = Array.Empty<object>() });
    var nullPrediction = Snapshot([new { instance = pnp + "_0", predict = (bool?)null }]);
    Assert(SmartAttributeService.ParseDisks(nullPrediction).Disks.Single().PredictText == "不可用"
        && DiskHealthService.ParseDisks(nullPrediction).Single().PredictFailure is null,
        "null prediction must remain unavailable on both SMART pages");
    var explicitFalse = Snapshot([new { instance = pnp + "_0", predict = false }]);
    Assert(SmartAttributeService.ParseDisks(explicitFalse).Disks.Single().PredictText == "未预测故障"
        && DiskHealthService.ParseDisks(explicitFalse).Single().PredictFailure == false,
        "an explicit false prediction must remain distinguishable from missing data");
    var conflict = Snapshot([new { instance = pnp + "_0", predict = true }, new { instance = pnp + "_0", predict = false }]);
    Assert(SmartAttributeService.ParseDisks(conflict).Disks.Single().PredictText == "不可用"
        && DiskHealthService.ParseDisks(conflict).Single().PredictFailure is null,
        "contradictory records must not assign a healthy or failed prediction to either page");
    Assert(SmartAttributeService.ParseDisks(Snapshot([], [raw[0], raw[0]])).Disks.Single().Attributes.Count == 0,
        "duplicate raw-data identities must remain unavailable instead of silently overwriting one row");
    var duplicateDevice = SmartAttributeService.ParseDisks(Snapshot([], deviceRows: [devices[0], devices[0]])).Disks;
    Assert(duplicateDevice.All(disk => disk.Attributes.Count == 0 && disk.PredictText == "不可用"),
        "repeated PNP devices must not share another disk's attributes");
    var unsupported = SmartAttributeService.ParseDisks(Snapshot([], [])).Disks.Single();
    Assert(unsupported.Error?.Contains("NVMe") == true, "missing ATA attributes must explain the NVMe protocol boundary");
    Assert(SmartAttributeService.ParseDisks("{\"devices\":[]}").Error?.Contains("物理磁盘") == true
        && DiskHealthService.Summarize([], []).Contains("物理磁盘"), "empty device results must identify physical-disk availability");

    var pendingQuery = new TaskCompletionSource<(int ExitCode, string StdOut, string? StdErr)>(TaskCreationOptions.RunContinuationsAsynchronously);
    var queryRuns = 0;
    var query = new SmartQueryService(() => { Interlocked.Increment(ref queryRuns); return pendingQuery.Task; });
    var reads = new[] { query.ReadAsync(), query.ReadAsync(), query.ReadAsync() };
    Assert(queryRuns == 1 && reads.All(read => !read.IsCompleted),
        "concurrent page refreshes must await one asynchronous query");
    pendingQuery.SetResult((0, explicitFalse, null));
    var sharedResults = await Task.WhenAll(reads);
    Assert(queryRuns == 1 && sharedResults.All(result => result.StdOut == explicitFalse),
        "concurrent callers must receive the same successful query snapshot");
    await query.ReadAsync();
    Assert(queryRuns == 1, "a subsequent page refresh must reuse the short-lived successful snapshot");
    var retryRuns = 0;
    var retry = new SmartQueryService(() => Task.FromResult(++retryRuns switch
    {
        1 => (1, "", (string?)"fixture failure"),
        2 => (0, "invalid JSON", (string?)null),
        _ => (0, explicitFalse, (string?)null)
    }));
    await retry.ReadAsync(); await retry.ReadAsync(); await retry.ReadAsync(); await retry.ReadAsync();
    Assert(retryRuns == 3, "process and parse failures must be retryable immediately; only a valid success may be cached");

    FileSafetyFixtures.Run(root);
    Console.WriteLine($"PASS: results ({assertions} assertions: hashes, coverage, duplicates, SMART identity and async cache)");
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

void Assert(bool condition, string message)
{
    assertions++;
    if (!condition) throw new InvalidOperationException(message);
}
