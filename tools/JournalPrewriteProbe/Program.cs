using System.Text.Json;
using WinKit.Core;
internal static class Program
{
    private static int _checks;
    private static readonly RegPath First = new(HiveKind.CurrentUser, @"Software\Fixture\First");
    private static readonly RegPath Second = new(HiveKind.CurrentUser, @"Software\Fixture\Second");
    private static readonly (HiveKind Hive, string SubKey)[] Tracked = [(First.Hive, First.SubKey)];
    private sealed class Refusal : Exception;
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        _checks++; Console.WriteLine("PASS " + name);
    }
    private static void Refuses(Action action)
    {
        try { action(); } catch (Refusal) { return; }
        throw new Exception("Prewrite refusal was not propagated unchanged.");
    }
    private static async Task RefusesAsync(Func<Task> action)
    {
        try { await action(); } catch (Refusal) { return; }
        throw new Exception("Async prewrite refusal was not propagated unchanged.");
    }
    private static ChangeJournal Journal(string root, string scenario)
    {
        Reg.Reset(); Reg.ExternalSet(First, "scanned-old");
        return new(Path.Combine(root, scenario));
    }
    private static string AssertDurablePending(ChangeJournal journal)
    {
        var paths = Directory.GetFiles(journal.StorageDirectory, "*.json.pending");
        Check(journal.IsOperationActive && paths.Length == 1, "Validation runs after durable save while operation lease is held");
        var stored = JsonSerializer.Deserialize<OperationSnapshot>(File.ReadAllText(paths[0]))!;
        Check(stored.Keys.Count == 1 && stored.Keys[0].Values[0].Data!.GetValue<string>() == "scanned-old",
            "Persisted pending snapshot captured original registry value before external change");
        Check(journal.ListBackups().Count == journal.SessionCount, "Pending validation record is never offered as restorable backup");
        return paths[0];
    }
    private static void AssertRefusal(ChangeJournal journal, int actionCalls, int reportCalls, int stateChanges)
    {
        Check(actionCalls == 0 && Reg.Writes == 0, "Prewrite refusal performs zero action and registry writes");
        Check(Reg.Read(First) == "external-new" && Reg.RestoreCreates == 0, "External new registry value is preserved with zero restore calls");
        Check(journal.SessionCount == 0 && !journal.CanUndo, "Refused record never enters undo session");
        Check(!journal.IsOperationActive && stateChanges == 2, "Refused operation releases lease and emits balanced busy notifications");
        Check(reportCalls == 0, "Refusal does not enter mutation failure or automatic rollback reporting");
        Check(journal.ListBackups().Count == 0 && Directory.GetFiles(journal.StorageDirectory).Length == 0,
            "Refused uncommitted snapshot is removed without exposing a backup");
    }
    private static void SyncRefusal(string root)
    {
        var journal = Journal(root, "sync-refusal");
        int actions = 0, reports = 0, states = 0;
        journal.ResultReported += _ => reports++;
        journal.OperationStateChanged += () => states++;
        Refuses(() => journal.Record("sync refused", Tracked, () => { actions++; Reg.DeleteTree(First); },
            validateBeforeWrite: () =>
            {
                AssertDurablePending(journal);
                Reg.ExternalSet(First, "external-new"); // deterministic stand-in for an external writer
                throw new Refusal();
            }));
        AssertRefusal(journal, actions, reports, states);
    }
    private static async Task AsyncRefusal(string root)
    {
        var journal = Journal(root, "async-refusal");
        int actions = 0, reports = 0, states = 0;
        journal.ResultReported += _ => reports++;
        journal.OperationStateChanged += () => states++;
        await RefusesAsync(async () => await journal.RecordAsync("async refused", Tracked,
            () => { actions++; Reg.DeleteTree(First); return Task.CompletedTask; }, validateBeforeWrite: () =>
            {
                AssertDurablePending(journal); Reg.ExternalSet(First, "external-new"); throw new Refusal();
            }));
        AssertRefusal(journal, actions, reports, states);
    }
    private static void BatchRefusal(string root)
    {
        var journal = Journal(root, "batch-refusal");
        Reg.ExternalSet(Second, "second-old");
        int actions = 0;
        var tracked = new[] { (First.Hive, First.SubKey), (Second.Hive, Second.SubKey) };
        Refuses(() => journal.Record("whole batch", tracked,
            () => { actions++; Reg.DeleteTree(First); Reg.DeleteTree(Second); }, validateBeforeWrite: () =>
            {
                var pending = Directory.GetFiles(journal.StorageDirectory, "*.pending").Single();
                Check(JsonSerializer.Deserialize<OperationSnapshot>(File.ReadAllText(pending))!.Keys.Count == 2,
                    "Batch persists every target before validating complete batch");
                Reg.ExternalSet(Second, "second-external-new");
                if (Reg.Read(First) != "scanned-old" || Reg.Read(Second) != "second-old") throw new Refusal();
            }));
        Check(actions == 0 && Reg.Writes == 0 && Reg.RestoreCreates == 0
            && Reg.Read(First) == "scanned-old" && Reg.Read(Second) == "second-external-new",
            "Changed later batch target preserves every external value and prevents first target deletion");
        Check(journal.SessionCount == 0 && !journal.IsOperationActive && journal.ListBackups().Count == 0,
            "Rejected batch leaves no committed record or busy lease");
    }
    private static void LockedPending(string root)
    {
        var journal = Journal(root, "locked-pending");
        journal.Record("earlier record", Array.Empty<(HiveKind, string)>(), () => { });
        var earlier = journal.ListBackups().Single().FullName;
        var earlierBytes = File.ReadAllBytes(earlier);
        int reports = 0, actions = 0;
        journal.ResultReported += _ => reports++;
        FileStream? locked = null; string pending = "";
        try
        {
            Refuses(() => journal.Record("locked refused", Tracked, () => actions++, validateBeforeWrite: () =>
            {
                pending = AssertDurablePending(journal);
                locked = new FileStream(pending, FileMode.Open, FileAccess.Read, FileShare.Read);
                Reg.ExternalSet(First, "external-new"); throw new Refusal();
            }));
            Check(File.Exists(pending) && journal.ListBackups().Count == 1 && journal.ListBackups()[0].FullName == earlier,
                "Locked rejected pending file remains hidden and never becomes a restorable backup");
            Check(journal.SessionCount == 1 && journal.LastTitle == "earlier record"
                && earlierBytes.SequenceEqual(File.ReadAllBytes(earlier)), "Refusal preserves all earlier session records and their backup bytes");
            Check(actions == 0 && reports == 0 && Reg.Writes == 0 && Reg.RestoreCreates == 0
                && Reg.Read(First) == "external-new" && !journal.IsOperationActive,
                "Pending cleanup failure still performs no write, restore, commit or busy leak");
        }
        finally { locked?.Dispose(); if (File.Exists(pending)) File.Delete(pending); }
    }
    private static void SuccessfulValidation(string root)
    {
        var journal = Journal(root, "valid-success");
        var snapshot = journal.Record("valid mutation", Tracked, () =>
        {
            Check(journal.IsOperationActive && Directory.GetFiles(journal.StorageDirectory, "*.pending").Length == 0
                && journal.ListBackups().Count == 1, "Passing validation promotes durable recovery backup before first write");
            Reg.DeleteTree(First);
        }, validateBeforeWrite: () => AssertDurablePending(journal));
        Check(snapshot.SavedFilePath!.EndsWith(".json", StringComparison.Ordinal) && journal.SessionCount == 1
            && !journal.IsOperationActive && Reg.Read(First) is null, "Validated mutation commits normal undo record and releases busy");
        var undone = journal.UndoLastResult();
        Check(undone.Succeeded && Reg.Read(First) == "scanned-old" && !journal.CanUndo,
            "Successful validated mutation retains existing undo behavior");
    }
    private static async Task AsyncActionFailure(string root)
    {
        var journal = Journal(root, "async-action-failure"); int reports = 0;
        journal.ResultReported += _ => reports++;
        try
        {
            await journal.RecordAsync("real action failure", Tracked, async () =>
            {
                Reg.DeleteTree(First); await Task.Yield(); throw new InvalidOperationException("action failed");
            }, validateBeforeWrite: () => AssertDurablePending(journal));
            throw new Exception("Action failure was swallowed.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "action failed") { }
        Check(Reg.RestoreCreates == 1 && Reg.Read(First) == "scanned-old" && reports == 1,
            "Actual mutation failure after passing validation still automatically restores snapshot");
        Check(journal.SessionCount == 0 && !journal.IsOperationActive && journal.ListBackups().Count == 0,
            "Actual async action failure keeps previous rollback cleanup semantics");
    }
    private static void PersistenceFailure(string root)
    {
        Reg.Reset(); Reg.ExternalSet(First, "scanned-old");
        var blocker = Path.Combine(root, "storage-is-file"); File.WriteAllText(blocker, "fixture only");
        var journal = new ChangeJournal(blocker); int validations = 0, actions = 0;
        try
        {
            journal.Record("cannot save", Tracked, () => actions++, validateBeforeWrite: () => validations++);
            throw new Exception("Save failure was swallowed.");
        }
        catch (IOException) { }
        Check(validations == 0 && actions == 0 && Reg.Writes == 0 && Reg.RestoreCreates == 0,
            "Failed persistence never invokes validation, action or restore");
        Check(journal.SessionCount == 0 && !journal.IsOperationActive, "Failed persistence releases operation lease without session entry");
    }
    private static void ValueScopeAndReadOnlyRestore(string root)
    {
        var journal = Journal(root, "value-scope");
        var child = First with { SubKey = First.SubKey + @"\Child" };
        Reg.ExternalSet(child, "child-original");
        Reg.Nodes[First]["Other"] = new(Microsoft.Win32.RegistryValueKind.String, "other-original");
        var snapshot = journal.Record("selected toggle", [], () =>
        {
            Reg.ExternalSet(First, "changed");
            Reg.Nodes[First]["Missing"] = new(Microsoft.Win32.RegistryValueKind.DWord, 1);
        }, trackedValues: [new(First, ["Command", "Missing"])]);
        Check(snapshot.Keys.Single().ValueNames!.Count == 2 && snapshot.Keys[0].Children.Count == 0 && Reg.ChildEnumerations == 0,
            "Value-only capture never traverses unrelated subkeys and remembers absent selected value");
        var backup = Path.Combine(root, "value-only-backup.json");
        File.Copy(snapshot.SavedFilePath!, backup);
        Reg.Nodes[First]["Other"] = new(Microsoft.Win32.RegistryValueKind.String, "external-other");
        Reg.ExternalSet(child, "external-child");
        Check(journal.UndoLastResult().Succeeded && Reg.Read(First) == "scanned-old" && !Reg.Nodes[First].ContainsKey("Missing") &&
            Reg.Nodes[First]["Other"].Data.ToString() == "external-other" && Reg.Read(child) == "external-child",
            "Undo restores only selected values and preserves external values and descendants");
        var preview = journal.PreviewBackup(backup);
        Check(preview.TargetsText.Contains("仅恢复指定值", StringComparison.Ordinal) && !preview.RequiresElevation,
            "Backup preview describes exact selected scope without requiring administrator");
        Reg.ExternalSet(First, "before-backup-restore");
        journal.RestoreBackup(backup, preview.ContentHash);
        Check(Reg.Read(First) == "scanned-old" && journal.UndoLastResult().Succeeded && Reg.Read(First) == "before-backup-restore" &&
            Reg.Nodes[First]["Other"].Data.ToString() == "external-other" && Reg.Read(child) == "external-child",
            "Persisted value-only restore and its undo recapture only selected values");

        Reg.Reset();
        var absent = SnapshotEngine.CaptureValues(First, ["Command"]);
        Reg.ExternalSet(First, "added");
        Reg.Nodes[First]["Other"] = new(Microsoft.Win32.RegistryValueKind.String, "keep");
        Reg.ExternalSet(child, "keep-child");
        SnapshotEngine.Restore(absent);
        Check(!Reg.Nodes[First].ContainsKey("Command") && Reg.Nodes[First].ContainsKey("Other") && Reg.Read(child) == "keep-child",
            "Previously absent root removes only selected values without deleting externally added key content");

        Reg.Reset(); Reg.ExternalSet(First, "unchanged"); Reg.ExternalSet(child, "unchanged-child");
        var identical = SnapshotEngine.Capture(First);
        SnapshotEngine.Restore(identical);
        Check(Reg.RestoreCreates == 0 && Reg.Writes == 0,
            "Identical registry tree restores through readonly comparison with zero writable opens");
        identical.Children[0].SubKey = null!;
        try { SnapshotEngine.Restore(identical); throw new Exception("Malformed child was accepted"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("路径或内容无效", StringComparison.Ordinal)) { }
        Check(Reg.Writes == 0, "Malformed child path is rejected before mutation without null reference failure");
        var legacy = JsonSerializer.Deserialize<OperationSnapshot>("{\"Keys\":[],\"Files\":[]}")!;
        Check(legacy.SystemSettings.Count == 0, "Old backup without SystemSettings remains compatible");
        var settings = new[]
        {
            new SystemSettingSnapshot { Kind = "ScheduledTaskEnabled", Target = @"\Fixture\Task", Value = "false" },
            new SystemSettingSnapshot { Kind = "ServiceStartType", Target = "FixtureService", Value = "demand" }
        };
        foreach (var setting in settings) setting.Validate();
        var systemJournal = new ChangeJournal(Path.Combine(root, "system-settings"));
        var recorded = systemJournal.Record("settings metadata", [], () => { }, systemSettings: settings);
        var stored = JsonSerializer.Deserialize<OperationSnapshot>(File.ReadAllText(recorded.SavedFilePath!))!;
        var systemPreview = systemJournal.PreviewBackup(recorded.SavedFilePath!);
        Check(recorded.KeyCount == 2 && stored.SystemSettings.Count == 2 && systemPreview.RequiresElevation &&
            systemPreview.TargetsText.Contains("FixtureService", StringComparison.Ordinal),
            "System settings persist, count and preview through journal without executing a system command");
    }

    private static async Task<int> Main()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "WinKit-JournalPrewrite-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            SyncRefusal(root); await AsyncRefusal(root); BatchRefusal(root); LockedPending(root);
            SuccessfulValidation(root); await AsyncActionFailure(root); PersistenceFailure(root);
            ValueScopeAndReadOnlyRestore(root);
            Console.WriteLine($"PASS: {_checks} source-linked journal prewrite checks; real registry operations: 0.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            if (Directory.Exists(root) && Path.GetDirectoryName(root) == AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
                && Path.GetFileName(root).StartsWith("WinKit-JournalPrewrite-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
    }
}
