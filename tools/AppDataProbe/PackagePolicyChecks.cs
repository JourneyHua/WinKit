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
                foreach (var argument in ProbeChildArguments("--pipe-descendant")) start.ArgumentList.Add(argument);
                using (var child = Process.Start(start)!)
                    Console.WriteLine(JsonSerializer.Serialize(new FixtureProcessIdentity(child.Id, child.StartTime.ToUniversalTime().Ticks)));
                return 0;
            case "--pipe-descendant": Thread.Sleep(8000); return 0;
            default: return 2;
        }
    }

    private sealed record FixtureProcessIdentity(int Pid, long StartTimeUtcTicks);

    private static string[] ProbeChildArguments(params string[] arguments)
        => string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? [Assembly.GetExecutingAssembly().Location, .. arguments]
            : arguments;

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
        output = "Name Id        Version Available Source\n----------------------------------------\nGit  Git.Git   2.9     2.10      winget\nGit  Git.Store 2.9     2.10      msstore";
        var inventory = native.ToList(); check = await apps.CheckUpdatesAsync(inventory);
        Check("unverified apps stay separate from one winget-source result", check.Error is null && inventory.Count == native.Count + 1 && native.All(x => x.WingetId == "") && inventory.Last().WingetId == "Git.Git");
        output = "Name Id        Version Available Source\n----------------------------------------\nGit  Git.Git   2.9     2.10      winget\n2 upgrades available.\nGit  Git.Store 2.9     2.10      winget";
        check = await apps.CheckUpdatesAsync(stale);
        Check("package row after table notice is malformed and preserves stale records", check.Error is not null && stale.Count == 1 && stale[0].LatestVersion == "2.10");
        var localized = AppManagerService.ParseWingetUpgradeTable(string.Join("\r\n",
            "名称                    ID                        版本               可用",
            "-----------------------------------------------------------------------------",
            "微信                    Tencent.WeChat.Universal  4.0.6.33           4.1.0.34",
            "foobar2000 汉化版 (x64) PeterPawlowski.foobar2000 v2.24.5 x64 汉化版 2.26.3",
            "Git                     Git.Git                   < 2.47.0           2.47.1",
            "Tool                    Vendor.Tool               Unknown            1.0",
            "4 升级可用。",
            "",
            "以下程序包有可用的升级，但需要显式目标才能进行升级：",
            "名称    ID              版本     可用",
            "-----------------------------------------",
            "Discord Discord.Discord 1.0.9001 1.0.9002",
            "1 程序包拥有阻止升级的包钉。使用 'winget pin' 命令查看和编辑包钉。使用 --include-pinned 参数可能显示更多结果。"));
        Check("winget tables split by display-width columns; headers, notices and secondary headers are not packages",
            localized.Select(x => x.Id).SequenceEqual(["Tencent.WeChat.Universal", "PeterPawlowski.foobar2000", "Git.Git", "Vendor.Tool", "Discord.Discord"])
            && localized[0].Name == "微信" && localized[0].AvailableVersion == "4.1.0.34"
            && localized[1].Name == "foobar2000 汉化版 (x64)" && localized[1].CurrentVersion == "v2.24.5 x64 汉化版" && localized[1].AvailableVersion == "2.26.3"
            && localized[2].CurrentVersion == "< 2.47.0" && localized[3].CurrentVersion == "Unknown");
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
        calls.Clear(); exit = unchecked((int)0x8A15002B); action = await tool.InstallOrUpdateToolAsync(item);
        Check("installed tool has update label and no-upgrade is normal without reinstall", item.ActionButtonText == "更新" && action.Success && calls.Count == 1 && calls[0].Args[0] == "upgrade" && !calls[0].Args.Contains("--force"));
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
        Check("Scoop redirects both output encodings to UTF-8", script.Contains("[Console]::OutputEncoding=[Text.Encoding]::UTF8") && script.Contains("$OutputEncoding=[Console]::OutputEncoding"));
        Check("Scoop CLIXML shows decoded error text only", ScoopService.CleanPowerShellOutput("#< CLIXML\r\n<Objs xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><S S=\"Error\">中文错误_x000D__x000A_检查策略</S></Objs>") == "中文错误\r\n检查策略");
        Check("winget aliases never use current directory or PATH", AppManagerService.ResolveSystemTool("winget") == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe"));
        Check("winget-only rows keep explanatory text out of paths", new InstalledAppItem { Id = "winget:Fixture", WingetId = "Fixture" }.InstallLocation == "" && !new InstalledAppItem { Id = "winget:Fixture", WingetId = "Fixture" }.HasLocation);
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
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("Probe executable path is unavailable.");
        var values = new[] { "space value", "quote" + (char)34 + "inside", "&|;%!$()", "中文参数", "tail" + (char)92 };
        Console.WriteLine($"Process fixture host: {JsonSerializer.Serialize(host)}; assembly: {JsonSerializer.Serialize(Assembly.GetExecutingAssembly().Location)}.");
        string Details(string[] arguments, (int ExitCode, string StdOut, string? StdErr) result, TimeSpan elapsed)
            => JsonSerializer.Serialize(new { Host = host, Arguments = arguments, result.ExitCode, ElapsedMs = elapsed.TotalMilliseconds,
                StdOutLength = result.StdOut.Length, StdOut = result.StdOut[..Math.Min(result.StdOut.Length, 512)],
                StdErrLength = result.StdErr?.Length, StdErr = result.StdErr is { } error ? error[..Math.Min(error.Length, 512)] : null });

        var clock = Stopwatch.StartNew();
        var arguments = ProbeChildArguments(["--echo", .. values]);
        var echo = await AppManagerService.RunProcessAsync(host, arguments, TimeSpan.FromSeconds(5));
        string[]? actual = null; string? parseError = null;
        try { actual = JsonSerializer.Deserialize<string[]>(echo.StdOut); }
        catch (JsonException error) { parseError = error.Message; }
        Check($"structured runner preserves all special-character arguments; expected={JsonSerializer.Serialize(values)}; parseError={JsonSerializer.Serialize(parseError)}; {Details(arguments, echo, clock.Elapsed)}",
            echo.ExitCode == 0 && actual is not null && actual.SequenceEqual(values));
        clock.Restart(); arguments = ProbeChildArguments("--flood");
        var flooded = await AppManagerService.RunProcessAsync(host, arguments, TimeSpan.FromSeconds(4));
        Check($"both output streams are capped and excess output fails; limit={AppManagerService.ProcessOutputLimit}; {Details(arguments, flooded, clock.Elapsed)}",
            flooded.ExitCode == -1 && flooded.StdOut.Length <= AppManagerService.ProcessOutputLimit && flooded.StdErr?.Contains("上限") == true && clock.Elapsed < TimeSpan.FromSeconds(5));
        clock.Restart(); arguments = ProbeChildArguments("--pipe-parent");
        var inherited = await AppManagerService.RunProcessAsync(host, arguments, TimeSpan.FromMilliseconds(1200));
        FixtureProcessIdentity? descendant = null;
        try { descendant = JsonSerializer.Deserialize<FixtureProcessIdentity>(inherited.StdOut.Trim()); }
        catch (JsonException) { }
        try { Check($"exited parent with inherited pipe obeys total timeout; {Details(arguments, inherited, clock.Elapsed)}",
            inherited.ExitCode == -1 && descendant is { Pid: > 0, StartTimeUtcTicks: > 0 } && inherited.StdErr?.Contains("超时") == true && clock.Elapsed < TimeSpan.FromSeconds(3)); }
        finally
        {
            if (descendant is { Pid: > 0, StartTimeUtcTicks: > 0 })
            {
                try
                {
                    using var child = Process.GetProcessById(descendant.Pid);
                    if (!child.HasExited)
                    {
                        if (child.StartTime.ToUniversalTime().Ticks != descendant.StartTimeUtcTicks)
                            Console.Error.WriteLine($"WARN fixture process identity changed; skipped cleanup for PID {descendant.Pid}.");
                        else
                        {
                            child.Kill(true);
                            if (!child.WaitForExit(2000)) Console.Error.WriteLine($"WARN fixture process cleanup timed out for PID {descendant.Pid}.");
                        }
                    }
                }
                catch (ArgumentException) { }
                catch (Exception ex) { Console.Error.WriteLine($"WARN fixture process cleanup failed for PID {descendant.Pid}: {ex.Message}"); }
            }
        }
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
