using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using WinKit.Core;
using WinKit.Services;

internal static partial class Program
{
    private static int Child(string[] args)
    {
        switch (args[0])
        {
            case "--echo": Console.WriteLine(JsonSerializer.Serialize(args.Skip(1))); return 0;
            case "--flood":
                for (var i = 0; i < 512; i++) { Console.Out.Write(new string('o', 4096)); Console.Error.Write(new string('e', 4096)); }
                return 0;
            case "--pipe-parent":
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location); start.ArgumentList.Add("--pipe-descendant");
                using (var child = Process.Start(start)!) Console.WriteLine(child.Id);
                return 0;
            case "--pipe-descendant": Thread.Sleep(8000); return 0;
            default: return 2;
        }
    }

    private static InstalledSoftwareSnapshotCache EmptySnapshot()
        => new(() => [], () => [], () => new Dictionary<string, string>());

    private static async Task CheckPackagePoliciesAsync()
    {
        var native = new List<InstalledAppItem>
        {
            new() { Id = "desktop:one", Name = "Git", Publisher = "one" },
            new() { Id = "desktop:two", Name = "Git", Publisher = "two" },
            new() { Id = "desktop:github", Name = "GitHub Desktop" },
            new() { Id = "store:prefix", Name = "Git", PackageFullName = "Git.GitHub_1.0_x64__fixture" }
        };
        var upgrade = new WingetUpgradeEntry { Name = "Git", Id = "Git.Git", CurrentVersion = "2.9", AvailableVersion = "2.10" };
        Check("display name/publisher/substring/AppX prefix cannot assign winget identity", AppManagerService.MatchApp(native, upgrade) is null);
        var verified = new InstalledAppItem { Id = "winget:Git.Git", WingetId = "Git.Git", LatestVersion = "2.10", Name = "Git" };
        Check("source-bound winget identity matches exactly", ReferenceEquals(AppManagerService.MatchApp([verified], upgrade), verified));
        var calls = new List<(string Executable, string[] Args)>();
        var exit = 23; var output = "Successfully installed 成功安装 No available upgrade";
        PackageCommandRunner runner = (exe, args, _) => { calls.Add((exe, args.ToArray())); return Task.FromResult((exit, output, (string?)"fixture failure")); };
        var apps = new AppManagerService(new ChangeJournal(), EmptySnapshot(), () => [], runner);
        var stale = new List<InstalledAppItem> { verified };
        var check = await apps.CheckUpdatesAsync(stale);
        Check("ordinary nonzero scan preserves stale records and version", check.Error is not null && stale.Count == 1 && stale[0].LatestVersion == "2.10");
        exit = 0; output = "Unknown output"; check = await apps.CheckUpdatesAsync(stale);
        Check("unknown zero-exit format preserves stale records", check.Error is not null && stale[0].LatestVersion == "2.10");
        output = "Name Id Version Available Source\n-------------------------------------------\nbroken"; check = await apps.CheckUpdatesAsync(stale);
        Check("malformed table preserves stale records", check.Error is not null && stale[0].LatestVersion == "2.10");
        output = "Name Id Version Available Source\n-------------------------------------------\nGit Git.Git 2.9 2.10 winget\nGit Git.Store 2.9 2.10 msstore";
        var inventory = native.ToList(); check = await apps.CheckUpdatesAsync(inventory);
        Check("unverified apps stay separate from one winget-source result", check.Error is null && inventory.Count == native.Count + 1 && native.All(x => x.WingetId == "") && inventory.Last().WingetId == "Git.Git");
        Check("upgrade query pins the winget source", calls.Last().Args.Contains("--source") && calls.Last().Args[Array.IndexOf(calls.Last().Args, "--source") + 1] == "winget");
        exit = unchecked((int)0x8A15002B); output = "localized empty"; check = await apps.CheckUpdatesAsync(stale);
        Check("documented empty-upgrade status clears stale results", check.Error is null && stale.Count == 0);
        exit = 0; output = "Name Id Version Available Source\n-------------------------------------------\n"; stale.Add(verified);
        check = await apps.CheckUpdatesAsync(stale);
        Check("valid empty upgrade table clears stale rows", check.Error is null && stale.Count == 0);
        var malicious = "Vendor.A " + (char)34 + "&|;%!$()";
        verified = new InstalledAppItem { Id = "winget:" + malicious, WingetId = malicious, Name = "fixture" };
        exit = 19; output = "Successfully installed 成功安装"; calls.Clear();
        var action = await apps.UpgradeAppAsync(verified);
        Check("app nonzero success-text remains failure without retry", !action.Success && calls.Count == 1);
        Check("dynamic ID remains one exact argument and source is pinned", calls[0].Args[Array.IndexOf(calls[0].Args, "--id") + 1] == malicious && calls[0].Args.Contains("--source") && !calls[0].Args.Contains("--interactive"));
        calls.Clear(); action = await apps.UpgradeAppAsync(new() { Id = "desktop:unsafe", WingetId = "Git.Git" });
        Check("native row cannot execute stale inferred winget selector", !action.Success && calls.Count == 0);
        var runtime = new RuntimeCheckService(EmptySnapshot(), runner); calls.Clear();
        action = await runtime.InstallRuntimeAsync(new() { Name = "fixture", InstallId = malicious });
        Check("runtime nonzero success-text remains failure without interactive retry", !action.Success && calls.Count == 1 && calls[0].Args.Contains("--source"));
        var tool = new SystemToolCatalogService(EmptySnapshot(), runner, _ => false); calls.Clear();
        var item = new SystemToolItem { Name = "fixture", WingetId = malicious, IsInstalled = true, ExecutablePath = "fixture.exe" };
        action = await tool.InstallOrUpdateToolAsync(item);
        Check("tool nonzero success-text remains failure without install fallback", !action.Success && calls.Count == 1 && calls[0].Args[0] == "upgrade" && calls[0].Args.Contains("--source"));
        Check("launcher false is surfaced", !tool.LaunchTool(item).Success);
        Check("launcher success is preserved", new SystemToolCatalogService(EmptySnapshot(), runner, _ => true).LaunchTool(item).Success);
        Check("launcher exception is surfaced", !new SystemToolCatalogService(EmptySnapshot(), runner, _ => throw new IOException("fixture")).LaunchTool(item).Success);
        Check("denied registry cannot prove uninstall even with missing executable", AppManagerService.UninstallCompletion(Reg.OpenStatus.Denied, CleanupPathState.Missing) == CleanupPathState.Unknown);
        Check("unknown executable cannot prove uninstall", AppManagerService.UninstallCompletion(Reg.OpenStatus.Ok, CleanupPathState.Unknown) == CleanupPathState.Unknown);
        Check("confirmed missing registry can complete uninstall", AppManagerService.UninstallCompletion(Reg.OpenStatus.NotFound, CleanupPathState.Exists) == CleanupPathState.Missing);
        Check("existing evidence keeps uninstall pending", AppManagerService.UninstallCompletion(Reg.OpenStatus.Ok, CleanupPathState.Exists) == CleanupPathState.Exists);

        var user = Path.Combine(_fixtureRoot, "scoop user ' &;%!$"); var global = Path.Combine(_fixtureRoot, "scoop global");
        foreach (var root in new[] { user, global })
        { var dir = Path.Combine(root, "apps", "same", "current"); Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "manifest.json"), """{"version":"1.0"}"""); }
        var bin = Path.Combine(user, "apps", "scoop", "current", "bin"); Directory.CreateDirectory(bin); File.WriteAllText(Path.Combine(bin, "scoop.ps1"), "throw 'must never run'");
        var scoop = new ScoopService([new(user, false), new(global, true)], File.ReadAllText, runner);
        var packages = scoop.Load().Where(p => p.Name == "same").ToArray();
        Check("same package across custom user/global roots remains two identities", packages.Length == 2 && packages.Select(p => p.Root).Distinct().Count() == 2 && packages.Count(p => p.IsGlobal) == 1);
        var scoopApps = new AppManagerService(new ChangeJournal(), EmptySnapshot(), () => packages.ToList()).LoadAll();
        Check("application inventory preserves root and scope identity", scoopApps.Count == 2 && scoopApps.Select(p => p.Id).Distinct().Count() == 2);
        calls.Clear(); exit = 0; var result = await scoop.RunPackageAsync(global, "same", true, "uninstall");
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(calls.Single().Args.Last()));
        Check("Scoop executes PowerShell encoded script without cmd or policy bypass", result.Ok && calls[0].Executable == "powershell.exe" && calls[0].Args.Contains("-EncodedCommand") && !calls[0].Args.Contains("-ExecutionPolicy"));
        Check("global Scoop command binds both roots and global scope", script.Contains("$env:SCOOP_GLOBAL='" + global.Replace("'", "''") + "'") && script.Contains("'--global'") && script.Contains(user.Replace("'", "''")));
        calls.Clear(); result = await scoop.RunPackageAsync(user, "same", false, "update"); script = Encoding.Unicode.GetString(Convert.FromBase64String(calls.Single().Args.Last()));
        Check("user Scoop command targets its own root without global switch", result.Ok && !script.Contains("'--global'") && script.Contains("$env:SCOOP='" + user.Replace("'", "''") + "'"));
        calls.Clear(); result = await scoop.RunPackageAsync(user, "same;whoami", false, "uninstall");
        Check("Scoop command package injection blocked before process", !result.Ok && calls.Count == 0);
        result = await scoop.RunPackageAsync(global, "same", false, "uninstall");
        Check("Scoop mismatched scope blocked before process", !result.Ok && calls.Count == 0);
        Console.WriteLine("PASS: package identities, source/exit policies, root scope, launch and tri-state fixtures.");
    }

    private static async Task CheckProcessBudgetAsync()
    {
        var assembly = Assembly.GetExecutingAssembly().Location; var host = Environment.ProcessPath!;
        var values = new[] { "space value", "quote" + (char)34 + "inside", "&|;%!$()", "中文参数", "tail" + (char)92 };
        var echo = await AppManagerService.RunProcessAsync(host, new[] { assembly, "--echo" }.Concat(values).ToArray(), TimeSpan.FromSeconds(5));
        Check("structured runner preserves all special-character arguments", echo.ExitCode == 0 && JsonSerializer.Deserialize<string[]>(echo.StdOut)!.SequenceEqual(values));
        var clock = Stopwatch.StartNew();
        var flooded = await AppManagerService.RunProcessAsync(host, new[] { assembly, "--flood" }, TimeSpan.FromSeconds(4));
        Check("both output streams are capped and excess output fails", flooded.ExitCode == -1 && flooded.StdOut.Length <= AppManagerService.ProcessOutputLimit && flooded.StdErr!.Contains("上限") && clock.Elapsed < TimeSpan.FromSeconds(5));
        clock.Restart(); var inherited = await AppManagerService.RunProcessAsync(host, new[] { assembly, "--pipe-parent" }, TimeSpan.FromMilliseconds(1200));
        try { Check("exited parent with inherited pipe obeys total timeout", inherited.ExitCode == -1 && clock.Elapsed < TimeSpan.FromSeconds(3)); }
        finally { if (int.TryParse(inherited.StdOut.Trim(), out var pid)) { try { using var child = Process.GetProcessById(pid); child.Kill(true); } catch (ArgumentException) { } } }
        Console.WriteLine($"PASS: process output and inherited-pipe budget fixtures ({clock.ElapsedMilliseconds} ms inherited case).");
    }

    private static void CheckRuntimeIdentityAndVersions()
    {
        var packages = new[]
        {
            "Microsoft.WindowsAppRuntime.1.6_6000.9_x86__fixture", "Microsoft.WindowsAppRuntime.1.6_6000.10_arm64__fixture",
            "Microsoft.WindowsAppRuntime.1.7_7000.1_x64__fixture"
        }.Select(p => new InstalledStorePackage(HiveKind.CurrentUser, "Fixture/Store", p, "runtime", "")).ToArray();
        var snapshot = new InstalledSoftwareSnapshotCache(() => [], () => packages, () => new Dictionary<string, string>());
        var runtime = new RuntimeCheckService(snapshot); var items = new List<RuntimeComponentItem>(); Invoke<object?>(runtime, "AddWindowsAppRuntime", items);
        Check("x86 ARM64 or other version family cannot satisfy x64 1.6", !items.Single(x => x.Key == "winappruntime").IsInstalled);
        Check("other architecture and family remain independently visible", items.Count == 4 && items.Any(x => x.Architecture == "arm64" && x.IsInstalled) && items.Count(x => !x.CanInstall) == 3);
        var compare = RuntimeCheckService.RuntimeVersionComparer;
        Check("numeric runtime patch ordering handles 9 vs 10", compare.Compare("8.0.10", "8.0.9") > 0 && compare.Compare("6000.10", "6000.9") > 0);
        Check("semantic prerelease order and release precedence", compare.Compare("10.0.0-preview.10", "10.0.0-preview.9") > 0 && compare.Compare("10.0.0", "10.0.0-rc.1") > 0);
        Check("malformed versions sort below valid versions with deterministic fallback", compare.Compare("unknown", "8.0.1") < 0 && compare.Compare("broken-z", "broken-a") > 0);
    }
}
