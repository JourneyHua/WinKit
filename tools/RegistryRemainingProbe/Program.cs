using System.IO;
using System.Reflection;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

static partial class Program
{
    private static int _passed, _failed;
    private static void Check(string name, bool ok)
    {
        if (ok) { _passed++; Console.WriteLine("PASS " + name); }
        else { _failed++; Console.WriteLine("FAIL " + name); }
    }
    private static string State(int n, string label, string name = "Demo", string field = "STATE") => $"SERVICE_NAME: {name}\r\n {field} : {n} {label}\r\n";
    private static Task<(int, string, string?)> Reply(int code, string output, string? error = null) => Task.FromResult((code, output, error));
    private static readonly HiveKind Cu = HiveKind.CurrentUser, Lm = HiveKind.LocalMachine;
    private const string Classes = @"Software\Classes";
    private const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies";
    private static void SeedServer(string id, string server, string command, HiveKind? hive = null) => Reg.Seed(hive ?? Cu, $@"{Classes}\CLSID\{id}\{server}", "", command);
    private static RegistryAuditResult Clsids() => new RegistryAuditService(new ChangeJournal()).Load(RegistryCategory.InvalidClsid);
    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        if (!condition()) throw new TimeoutException("Fixture continuation did not complete");
    }
    public static async Task<int> Main()
    {
        try
        {
            Safety(); Associations(); ClsidFixtures(); PolicyFixtures(); ThisPcFixtures();
            UninstallRegistryFixtures();
            await ServiceFixtures(); await LoadQueueFixtures();
        }
        catch (Exception ex) { _failed++; Console.WriteLine("FAIL unexpected " + ex); }
        Console.WriteLine($"RESULT passed={_passed} failed={_failed}");
        return _failed == 0 ? 0 : 1;
    }
    private static void Safety()
    {
        var safety = new RegistryCleanupSafety((p, _) => p.Contains("exists") ? CleanupPathState.Exists : p.Contains("unknown") ? CleanupPathState.Unknown : CleanupPathState.Missing, s => s, [@"C:\fixture"]);
        Check("R02 unknown is not missing", safety.InspectCommand(@"C:\unknown.exe").State == CleanupPathState.Unknown);
        Check("R02 explicit missing command", safety.InspectCommand(@"C:\missing.exe").State == CleanupPathState.Missing);
        Check("R02 bare missing remains unknown", safety.InspectCommand("missing.exe").State == CleanupPathState.Unknown);
        Check("R02 bare resolvable command", safety.InspectCommand("exists.exe").State == CleanupPathState.Exists);
        Check("R02 relative module remains unknown", safety.InspectCommand(@"relative\missing.dll", true).State == CleanupPathState.Unknown);
        Check("R02 module arguments remain unknown", safety.InspectCommand(@"C:\missing.dll /inproc", true).State == CleanupPathState.Unknown);
        Check("R02 quoted local server arguments", safety.InspectCommand("\"C:\\missing.exe\" /Embedding").State == CleanupPathState.Missing);
        Check("R02 unquoted ambiguous server", safety.InspectCommand(@"C:\Program Files\missing.exe /Embedding").State == CleanupPathState.Unknown);
        Check("R02 unknown directory", safety.InspectDirectory(@"C:\unknown").State == CleanupPathState.Unknown);
        Check("R02 matching missing evidence", RegistryCleanupSafety.EvidenceStillMatches("x", "x", CleanupPathState.Missing));
        Check("R02 unknown cannot pass evidence", !RegistryCleanupSafety.EvidenceStillMatches("x", "x", CleanupPathState.Unknown));
        Check("R02 changed fingerprint blocked", !RegistryCleanupSafety.EvidenceStillMatches("x", "y", CleanupPathState.Missing));
    }
    private static void Associations()
    {
        Native.OpenResult = false;
        Check("R13 launcher false propagated", !FileAssocService.OpenDefaultAppsSettings(".abc").Ok);
        Native.OpenResult = true;
        Check("R13 launcher true propagated", FileAssocService.OpenDefaultAppsSettings(".abc").Ok);
        Check("P2-05 settings URI has no extension-as-app parameter", Native.LastTarget == "ms-settings:defaultapps");
        Reg.Reset();
        Reg.Seed(Cu, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.abc\UserChoice", "ProgId", "Fixture.Prog");
        Reg.Seed(Lm, $@"{Classes}\Fixture.Prog\shell\open\command", "", @"C:\machine.exe");
        Reg.Seed(Lm, $@"{Classes}\Fixture.Prog", "", "Machine Friendly");
        var assoc = new FileAssocService(new ChangeJournal()).Load().Single();
        Check("R30 UserChoice only extension enumerated", assoc.Extension == ".abc");
        Check("R30 definition falls back to HKLM", assoc.DefinitionHive == Lm && assoc.Command == @"C:\machine.exe" && assoc.FriendlyName == "Machine Friendly");
        Check("R30 choice source remains HKCU", assoc.Hive == Cu && assoc.IsUserChoice);
        Check("P2-35 UserChoice source path is actual key", assoc.SourcePath.EndsWith(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.abc\UserChoice", StringComparison.OrdinalIgnoreCase));
        Reg.Seed(Cu, $@"{Classes}\Fixture.Prog\shell\open\command", "", @"C:\user.exe");
        assoc = new FileAssocService(new ChangeJournal()).Load().Single();
        Check("R30 user command has precedence", assoc.DefinitionHive == Cu && assoc.Command == @"C:\user.exe");
        Check("R30 per-value friendly fallback", assoc.FriendlyName == "Machine Friendly");
        Reg.Seed(Cu, $@"{Classes}\Fixture.Prog\shell\open\command").Denied = true;
        assoc = new FileAssocService(new ChangeJournal()).Load().Single();
        Check("R30 unreadable override cannot fallback", assoc.Command.Length == 0);
        Reg.Reset();
        Reg.Seed(Cu, $@"{Classes}\.safe", "", "Fixture.Safe");
        var missingCommand = Path.Combine(Path.GetTempPath(), "missing-association.exe");
        Reg.Seed(Lm, $@"{Classes}\Fixture.Safe\shell\open\command", "", missingCommand);
        var confirmed = new FileAssocService(new ChangeJournal()).Load().Single();
        var revalidate = typeof(FileAssocService).GetMethod("IsStillInvalid", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check("R30 unchanged machine fallback can revalidate", (bool)revalidate.Invoke(null, new object[] { confirmed })!);
        Reg.Seed(Cu, $@"{Classes}\Fixture.Safe\shell\open\command", "", @"C:\override.exe");
        Check("R30 new user override invalidates confirmed source", !(bool)revalidate.Invoke(null, new object[] { confirmed })!);
    }
    private static void ClsidFixtures()
    {
        var fixtureDirectory = Path.Combine(Path.GetTempPath(), "WinKit-RegistryRemaining-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureDirectory);
        try { ClsidFixturesIn(fixtureDirectory); }
        finally
        {
            try { Directory.Delete(fixtureDirectory, recursive: true); }
            catch (Exception ex) { Console.WriteLine("WARN fixture cleanup failed " + fixtureDirectory + ": " + ex.Message); }
        }
    }
    private static void ClsidFixturesIn(string fixtureDirectory)
    {
        var missing = Path.Combine(fixtureDirectory, "missing.dll");
        var exists = Path.Combine(fixtureDirectory, "exists.dll");
        File.WriteAllText(exists, "fixture only");
        Reg.Reset(); SeedServer("{single}", "InprocServer32", missing);
        var one = Clsids().Items.Single();
        Check("R02 missing only server removable", one.CanRemove && one.RemovalFingerprint is not null);
        Check("R02 delete scoped to server", one.SubKey.EndsWith(@"\InprocServer32") && one.RemovalGuardSubKey == $@"{Classes}\CLSID\{{single}}");
        Reg.Seed(Cu, $@"{Classes}\CLSID\{{single}}\InprocServer32", "ThreadingModel", "Both");
        var journal = new ChangeJournal(); var blocked = false;
        try { new RegistryAuditService(journal).Remove(one); } catch (InvalidOperationException) { blocked = true; }
        Check("R02 parent fingerprint changes block mutation", blocked && journal.Writes == 0);
        Reg.Reset(); SeedServer("{dual}", "InprocServer32", missing); SeedServer("{dual}", "LocalServer32", "\"" + exists + "\" /Embedding");
        var validSibling = Clsids().Items;
        Check("R02 valid sibling blocks deletion", validSibling.Count == 1 && validSibling.All(i => !i.CanRemove && i.IsUncertain));
        Reg.Reset(); SeedServer("{dual}", "InprocServer32", missing); SeedServer("{dual}", "LocalServer32", "\"" + Path.ChangeExtension(missing, ".exe") + "\" /Embedding");
        Check("R02 two missing servers independently listed", Clsids().Items.Count(i => i.CanRemove) == 2);
        Reg.Seed(Cu, $@"{Classes}\CLSID\{{dual}}\TreatAs", "", "{other}");
        var activationMetadata = Clsids().Items;
        Check("R02 activation metadata blocks deletion", activationMetadata.Count == 2 && activationMetadata.All(i => !i.CanRemove && i.IsUncertain));
        Reg.Reset(); SeedServer("{denied}", "InprocServer32", missing); Reg.Seed(Cu, $@"{Classes}\CLSID\{{denied}}\LocalServer32").Denied = true;
        var unreadableSibling = Clsids().Items;
        Check("R02 unreadable sibling blocks deletion", unreadableSibling.Count == 1 && unreadableSibling.All(i => !i.CanRemove && i.IsUncertain));
        Reg.Reset(); SeedServer("{bare}", "InprocServer32", "unresolved-fixture.dll");
        Check("R02 unresolved server displayed uncertain", Clsids().Items.Single() is { CanRemove: false, IsUncertain: true });
        Reg.Reset();
        for (var i = 0; i < 15000; i++) Reg.Seed(Lm, $@"{Classes}\CLSID\{{limit{i}}}");
        Reg.Seed(Cu, $@"{Classes}\CLSID\{{overflow}}");
        var cap = Clsids(); Check("R02 CLSID budget shared across hives", cap.Scanned == 15000 && cap.Truncated);
    }
    private static void PolicyFixtures()
    {
        Reg.Reset();
        for (var i = 0; i < 3100; i++) Reg.Seed(Cu, Policies, "p" + i, i);
        Reg.Seed(Lm, Policies, "machine", 1);
        var audit = new RegistryAuditService(new ChangeJournal());
        var r = audit.Load(RegistryCategory.Policies);
        Check("R32 value scan capped globally", r.Truncated && r.Scanned == 2999 && r.Items.Count == 2999);
        Check("R32 exhaustion stops later hive", !Reg.Opens.Any(s => s.StartsWith(Lm.ToString())));
        Check("R32 truncation explained", r.Note!.Contains("不完整"));
        Reg.Reset();
        for (var i = 0; i < 3100; i++) Reg.Seed(Cu, Policies + "\\empty" + i);
        r = audit.Load(RegistryCategory.Policies);
        Check("R32 empty trees consume budget", r.Truncated && r.Scanned == 0 && Reg.Opens.Count == 3000);
        Reg.Reset();
        for (var i = 0; i < 1500; i++) Reg.Seed(Cu, Policies, "a" + i, i);
        for (var i = 0; i < 1600; i++) Reg.Seed(Lm, Policies, "b" + i, i);
        r = audit.Load(RegistryCategory.Policies);
        Check("R32 budget shared across HKCU HKLM", r.Truncated && r.Scanned == 2998 && r.Items.Any(i => i.Hive == Lm));
        Reg.Reset(); Reg.Seed(Cu, Policies + @"\one\two\three", "beyond", 1);
        r = audit.Load(RegistryCategory.Policies);
        Check("R32 depth bound avoids deeper keys", r.Scanned == 0 && !Reg.Opens.Any(s => s.EndsWith("three")));
    }

    private static void ThisPcFixtures()
    {
        Reg.Reset();
        const string ns = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";
        Reg.Seed(Cu, ns + @"\{same-title-a}"); Reg.Seed(Lm, ns + @"\{same-title-b}");
        var items = new ThisPcService(new ChangeJournal()).LoadNodes(new[] { ("{same-title-c}", Cu), ("{same-title-a}", Cu) });
        Check("R31 same names retain distinct CLSIDs", items.Count == 3 && items.Select(i => i.Id).Distinct().Count() == 3);
        Check("R31 hidden same-title backup retained", items.Single(i => i.Id.EndsWith("{same-title-c}")).IsVisible == false);
        Check("P2-35 node source path preserves hive", items.Single(i => i.Id.EndsWith("{same-title-a}")).SourcePath.EndsWith(ns + @"\{same-title-a}", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task ServiceFixtures()
    {
        Check("R29 parse confirmed running", StartupServiceManager.ParseServiceStates(0, State(4, "RUNNING"))?["Demo"] == ServiceRunState.Running);
        Check("R29 failed query unknown", StartupServiceManager.ParseServiceStates(5, State(1, "STOPPED")) is null);
        Check("R29 malformed field unknown", StartupServiceManager.ParseServiceStates(0, State(1, "STOPPED", field: "STATEFUL")) is null);
        Check("R29 inconsistent symbol unknown", StartupServiceManager.ParseServiceStates(0, State(1, "RUNNING")) is null);
        Check("R29 duplicate service unknown", StartupServiceManager.ParseServiceStates(0, State(1, "STOPPED") + State(4, "RUNNING")) is null);
        Check("R29 duplicate state unknown", StartupServiceManager.ParseServiceStates(0, State(1, "STOPPED") + " STATE: 1 STOPPED\r\n") is null);
        Check("R29 Chinese state field accepted", StartupServiceManager.ParseServiceStates(0, State(1, "STOPPED", field: "状态"))?["Demo"] == ServiceRunState.Stopped);
        Check("R29 Traditional field accepted", StartupServiceManager.ParseServiceStates(0, State(4, "RUNNING", field: "狀態"))?["Demo"] == ServiceRunState.Running);
        var calls = 0;
        var manager = new StartupServiceManager(new ChangeJournal(), (_, _, _) => { calls++; return Reply(0, State(2, "START_PENDING")); }, _ => Task.CompletedTask);
        var item = new WinServiceItem { ServiceName = "Demo", DisplayName = "Demo", State = ServiceRunState.Running };
        var result = await manager.StartOrStopServiceAsync(item, false);
        Check("R29 pending cannot issue toggle", !result.Success && calls == 1 && !item.CanToggle);
        calls = 0;
        manager = new StartupServiceManager(new ChangeJournal(), (_, args, _) => { calls++; return Reply(0, args.StartsWith("start") ? "" : calls == 1 ? State(1, "STOPPED") : State(2, "START_PENDING")); }, _ => Task.CompletedTask);
        result = await manager.StartOrStopServiceAsync(item, true);
        Check("R29 command success pending is not completion", !result.Success && item.State == ServiceRunState.StartPending && calls == 14);
        calls = 0;
        manager = new StartupServiceManager(new ChangeJournal(), (_, args, _) => { calls++; return Reply(0, args.StartsWith("start") ? "" : calls == 1 ? State(1, "STOPPED") : State(4, "RUNNING")); }, _ => Task.CompletedTask);
        result = await manager.StartOrStopServiceAsync(item, true);
        Check("R29 final queried state confirms completion", result.Success && item.IsRunning && calls == 3);
        Reg.Reset(); Reg.Seed(Lm, @"SYSTEM\CurrentControlSet\Services\Demo", "Type", 0x10); Reg.Seed(Lm, @"SYSTEM\CurrentControlSet\Services\Demo", "ImagePath", @"C:\fixture-missing.exe");
        manager = new StartupServiceManager(new ChangeJournal(), (_, _, _) => Reply(5, "", "denied"), _ => Task.CompletedTask);
        var services = await manager.LoadServicesAsync();
        Check("R29 query failure not shown stopped", services.Single().State == ServiceRunState.Unknown && manager.ServiceQueryError.Contains("denied"));
    }
    private static async Task LoadQueueFixtures()
    {
        Reg.Reset();
        var servicesReply = new TaskCompletionSource<(int, string, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasksReply = new TaskCompletionSource<(int, string, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serviceCalls = 0; var taskCalls = 0;
        AppManagerService.Runner = (exe, _, _) => Path.GetFileName(exe).Equals("sc.exe", StringComparison.OrdinalIgnoreCase) ? (++serviceCalls == 1 ? servicesReply.Task : Reply(0, State(4, "RUNNING"))) : (++taskCalls == 1 ? tasksReply.Task : Reply(0, "[]"));
        var vm = new StartupServiceViewModel(new ChangeJournal(), _ => { });
        vm.SubView = "services";
        vm.SubView = "tasks";
        vm.RefreshCommand.Execute(null); vm.RefreshCommand.Execute(null);
        Check("R28 busy requests queued not started concurrently", vm.IsBusy && serviceCalls == 1 && taskCalls == 0);
        servicesReply.SetResult((0, State(4, "RUNNING"), null));
        await Until(() => taskCalls == 1);
        Check("R28 task page request drained", vm.ShowTasks && vm.IsBusy && taskCalls == 1);
        tasksReply.SetResult((0, "[{\"TaskPath\":\"\\\\\",\"TaskName\":\"Fixture task\",\"State\":\"Ready\",\"Author\":\"Fixture\",\"Command\":\"fixture\"}]", null));
        await Until(() => !vm.IsBusy);
        Check("R28 coalesced duplicate refreshes", taskCalls == 1 && vm.Tasks.Single().TaskName == "Fixture task");
        vm.SubView = "services"; vm.SubView = "tasks";
        Check("R28 cached success does not reload", taskCalls == 1 && serviceCalls == 1 && vm.Tasks.Count == 1);
    }
}
