using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinKit.Core;
using WinKit.Services.Development;
using WinKit.ViewModels;
using WinKit.Views;

internal static class Program
{
    private static int _checks;
    private static string _root = "";
    [STAThread]
    public static int Main(string[] args)
    {
        _root = Path.Combine(AppContext.BaseDirectory, "fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        try
        {
            Console.WriteLine("EnvironmentProbe: fake runners/local PowerShell remoting stand-ins; no installs, removals or remote connections.");
            if (args.Contains("--automatic-metadata"))
            {
                AutomaticMetadata();
                Console.WriteLine($"PASS: {_checks} automatic metadata assertions.");
                return 0;
            }
            CatalogAndTransport();
            WinRmExitStatusAsync().GetAwaiter().GetResult();
            DetectionAndProvenanceAsync().GetAwaiter().GetResult();
            PlanGatesAsync().GetAwaiter().GetResult();
            TargetsAndRegistriesAsync().GetAwaiter().GetResult();
            ConfigurationAsync().GetAwaiter().GetResult();
            AutomaticMetadata();
            ViewAndLifecycle();
            Console.WriteLine($"PASS: {_checks} assertions across catalog, quoting, provenance, plans, targets, config and WPF view.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception ex) { Console.Error.WriteLine($"WARN fixture cleanup failed {_root}: {ex.Message}"); }
        }
    }
    private static void Check(bool condition, string label)
    {
        _checks++; if (!condition) throw new InvalidOperationException("FAIL: " + label);
    }
    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); } catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("FAIL (expected " + typeof(T).Name + "): " + label);
    }
    private static async Task ThrowsAsync<T>(Func<Task> action, string label) where T : Exception
    {
        try { await action(); } catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("FAIL (expected " + typeof(T).Name + "): " + label);
    }
    private static DevelopmentPathRegistry Paths(string key) => new(Path.Combine(_root, key + "-paths.json"));
    private static EnvironmentTargetRegistry Registry(string key) => new(Path.Combine(_root, key + "-targets.json"));
    private static ToolManagementService Service(FakeRunner runner, string key) => new(runner, new(runner, Registry(key)), Paths(key));
    private static DetectedTool Tool(ToolInventory inventory, string id) => inventory.Tools.Single(x => x.Definition.Id == id);
    private static EnvironmentTarget Ssh => new("registered:test", "Fake guest", EnvironmentTargetKind.Ssh, EnvironmentChannel.Ssh, EnvironmentPlatform.Posix, Address: "user@fake-host", State: EnvironmentState.Ready);

    private static void CatalogAndTransport()
    {
        var all = DevelopmentCatalog.GetAll().Concat(AgentCatalog.GetAll()).ToArray();
        Check(all.Length >= 70 && all.Select(x => x.Id).Distinct().Count() == all.Length, "catalog broad and IDs unique");
        Check(all.Single(x => x.Id == "opencode").NpmPackage == "@opencode/cli", "OpenCode current official identity");
        Check(all.Single(x => x.Id == "amp").LegacyNpmPackages!.Contains("@sourcegraph/amp"), "Amp legacy identity retained");
        Check(!DevelopmentPackageEvidence.Supports(all.Single(x => x.Id == "opencode"), "npm", EnvironmentPlatform.Windows), "OpenCode Windows package manager blocked");
        Check(DevelopmentPackageEvidence.Supports(all.Single(x => x.Id == "opencode"), "npm", EnvironmentPlatform.Posix), "OpenCode POSIX evidence retained");
        Check(!DevelopmentPackageEvidence.Supports(all.Single(x => x.Id == "amp"), "npm", EnvironmentPlatform.Windows), "Amp current CLI Windows through WSL boundary");
        Check(!DevelopmentPackageEvidence.Supports(all.Single(x => x.Id == "cline"), "code", EnvironmentPlatform.Windows), "unverified extension cannot manage");
        Check(DevelopmentPackageEvidence.Describe(all.Single(x => x.Id == "goose")).Contains("未核验"), "unsupported support label honest");
        Check(DevelopmentPackageEvidence.Sources.Where(x => x.Manager == "winget").All(x => x.Note.Contains("社区")), "community manifests not labeled vendor approval");
        Check(EnvironmentTransport.QuotePowerShell("a'b;$x") == "'a''b;$x'", "PowerShell single quote escaping");
        Check(EnvironmentTransport.QuotePosix("a'b;$(id)") == "'a'\"'\"'b;$(id)'", "POSIX single quote escaping");
        foreach (var unsafeAddress in new[] { "-oProxyCommand=cmd", "user:password@host", "host;id", "ssh://host", "a@b@c", "host\nwhoami", "host:22" })
            Check(!EnvironmentTransport.IsSafeAddress(unsafeAddress), "SSH option/password/command rejected");
        Check(EnvironmentTransport.IsSafeAddress("user@alias") && EnvironmentTransport.IsSafeAddress("user@[::1]"), "SSH alias and IPv6 supported");
        var command = EnvironmentTransport.Command(Ssh, "/tmp/a'b", ["x';$(id);$HOME", "--literal"]);
        Check(command.Executable == "ssh.exe" && command.Arguments.Contains("BatchMode=yes") && command.Arguments.Contains("StrictHostKeyChecking=yes"), "SSH strict noninteractive transport");
        Check(command.Arguments[^1].Contains("sh -lc '") && !command.Arguments.Contains("-t"), "remote command nested quoting and no TTY");
        Throws<ArgumentException>(() => EnvironmentTransport.Script(EnvironmentTarget.Local with { Id = "redirect" }, "x"), "local target cannot redirect");
        Throws<ArgumentException>(() => EnvironmentTransport.Script(Ssh with { Channel = EnvironmentChannel.WinRm }, "x"), "WinRM requires Windows platform");
        foreach (var invalid in new[] { "1.0;whoami", "$(id)", "../local", "1.*", "--help", "a b" }) Check(!ToolManagementService.IsValidVersion(invalid), "version injection/range blocked");
        Check(ToolManagementService.IsValidVersion("1.2.3-rc.1+build") && ToolManagementService.IsValidVersion("latest"), "explicit version and tag accepted");
        Check(!new EnvironmentCommandResult(0, Truncated: true).Success && !new EnvironmentCommandResult(0, TimedOut: true).Success && !new EnvironmentCommandResult(0, Cancelled: true).Success, "incomplete or canceled output is never success");
        Console.WriteLine("PASS: catalog evidence gates and shell/SSH boundaries");
    }
    private static async Task WinRmExitStatusAsync()
    {
        const string token = "0123456789abcdef0123456789abcdef";
        var target = new EnvironmentTarget("registered:winrm-fixture", "Fake WinRM", EnvironmentTargetKind.WinRm,
            EnvironmentChannel.WinRm, EnvironmentPlatform.Windows, Address: "fake-host", State: EnvironmentState.Ready);
        var runner = new DevelopmentCommandRunner();
        async Task<EnvironmentCommandResult> Run(string script, string behavior = "& $ScriptBlock")
        {
            // These functions replace both remoting cmdlets before the actual production wrapper executes.
            // Only the fixed local PowerShell process and harmless fixture scripts are started.
            var standIns = "function New-PSSessionOption{param($OpenTimeout,$OperationTimeout) [pscustomobject]@{}};"
                + "function Invoke-Command{[CmdletBinding()]param($ComputerName,$SessionOption,[scriptblock]$ScriptBlock) " + behavior + "};";
            return await runner.RunAsync(EnvironmentTransport.Script(EnvironmentTarget.Local,
                standIns + EnvironmentTransport.BuildWinRmScript(target.Address, script, token), TimeSpan.FromSeconds(15)));
        }
        var success = await Run("& cmd.exe /d /c 'echo fixture-manager-output'");
        Check(success.Success && success.StandardOutput.Contains("fixture-manager-output") && !success.StandardOutput.Contains("__WinKitExitToken"), "WinRM zero exit preserves output and hides completion object");
        var nonzero = await Run("& cmd.exe /d /c 'echo fixture-manager-failed-without-error & exit /b 23'");
        Check(!nonzero.Success && nonzero.ExitCode == 23 && nonzero.StandardOutput.Contains("failed-without-error"), "WinRM native nonzero without a terminating error reaches local exit status");
        var signed = await Run("$global:LASTEXITCODE=-1978335189");
        Check(!signed.Success && signed.ExitCode == -1978335189, "WinRM signed Windows installer exit status survives");
        Check(!(await Run("throw 'fixture-script-error'")).Success, "WinRM terminating script error fails");
        Check(!(await Run("", "Write-Output 'output-without-completion'")).Success, "WinRM missing completion fails closed");
        Check(!(await Run("", "[pscustomobject]@{__WinKitExitToken='" + token + "';ExitCode='0'}")).Success, "WinRM noninteger completion is rejected");
        Check(!(await Run("", "[pscustomobject]@{__WinKitExitToken='wrong-call';ExitCode=0}")).Success, "WinRM wrong-call completion is rejected");
        Check(!(await Run("Write-Output 'twice'", "& $ScriptBlock;& $ScriptBlock")).Success, "WinRM duplicate completion is rejected");
        var nativeExecutable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var native = EnvironmentTransport.Command(target, nativeExecutable, ["/d", "/c", "echo fixture-native & exit /b 17"]);
        var nativeStandIns = "function New-PSSessionOption{param($OpenTimeout,$OperationTimeout) [pscustomobject]@{}};"
            + "function Invoke-Command{[CmdletBinding()]param($ComputerName,$SessionOption,[scriptblock]$ScriptBlock) & $ScriptBlock};";
        var nativeResult = await runner.RunAsync(EnvironmentTransport.Script(EnvironmentTarget.Local, nativeStandIns + FakeRunner.Script(native, unwrapRemote: false), TimeSpan.FromSeconds(15)));
        Check(nativeResult.ExitCode == 17 && !nativeResult.Success && nativeResult.StandardOutput.Contains("fixture-native"), "WinRM native Command appends completion instead of exiting the remote scope: " + nativeResult);
        var fake = new FakeRunner(); var service = Service(fake, "winrm-status");
        var inventory = await service.DetectAsync(target, deep: true); var codex = Tool(inventory, "codex");
        fake.ManagementResult = success;
        Check((await service.ExecuteAsync(service.CreatePlan(inventory, codex, ToolAction.Update), true)).Success, "WinRM zero result allows successful fake management");
        fake.ManagementResult = nonzero;
        var failed = await service.ExecuteAsync(service.CreatePlan(inventory, codex, ToolAction.Update), true);
        Check(!failed.Success && !failed.Message.Contains("fixture-manager-failed"), "WinRM nonzero rejects fake management without exposing raw installer output");
        Console.WriteLine("PASS: WinRM completion/exit0/nonzero/signed/error/missing/malformed/duplicate via local remoting stand-ins");
    }
    private static async Task DetectionAndProvenanceAsync()
    {
        var r = new FakeRunner(); var service = Service(r, "detect");
        var fast = await service.DetectAsync(EnvironmentTarget.Local);
        Check(Tool(fast, "codex").Presence == ToolPresence.Installed && Tool(fast, "codex").SourceManager == "", "initial paths do not claim package provenance");
        Check(Tool(fast, "claude-desktop").Presence == ToolPresence.Unknown && Tool(fast, "venv").Presence == ToolPresence.Unknown, "pathless products remain unknown");
        Check(!r.Calls.Any(c => FakeRunner.Script(c).Contains("'ls'")), "initial scan avoids package/version inventory");
        r.ProbeOutput = "{broken";
        var broken = await service.DetectAsync(EnvironmentTarget.Local);
        Check(Tool(broken, "python").Presence == ToolPresence.Unknown, "malformed path probe not absent");
        r.ProbeOutput = "[]"; r.ProbeTruncated = true;
        Check(Tool(await service.DetectAsync(EnvironmentTarget.Local), "python").Presence == ToolPresence.Unknown, "truncated valid JSON not absent");
        r.ProbeOutput = null; r.ProbeTruncated = false;
        var deep = await service.DetectAsync(EnvironmentTarget.Local, deep: true);
        Check(Tool(deep, "codex") is { SourceManager: "npm", SourcePackage: "@openai/codex", Version: "fixture-version", PackageVersion: "1.0.0" }, "npm current package and prefix confirmed");
        r.Paths["codex"] = @"D:\other\codex.cmd";
        Check(Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "codex").SourceManager == "来源冲突", "PATH prefix collision blocks source inference");
        r.Paths["codex"] = @"C:\Fake\npm\nested\codex.cmd";
        var nested = await service.DetectAsync(EnvironmentTarget.Local, deep: true);
        Check(Tool(nested, "codex") is { SourceManager: "来源冲突", PackageVersion: "1.0.0", Presence: ToolPresence.Installed }, "nested npm path is not accepted as package ownership");
        Throws<InvalidOperationException>(() => service.CreatePlan(nested, Tool(nested, "codex"), ToolAction.Update), "ambiguous nested path cannot enable management");
        r.Paths["codex"] = @"C:\Fake\npm\npm.cmd";
        Check(Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "codex").SourceManager == "来源冲突", "another command under npm prefix cannot claim this executable");
        r.Paths.Remove("codex");
        var registration = await service.DetectAsync(EnvironmentTarget.Local, deep: true);
        Check(Tool(registration, "codex") is { Presence: ToolPresence.Installed, Executable: "", PackageVersion: "1.0.0", SourceManager: "来源冲突" } && Tool(registration, "codex").VersionEvidence.Contains("只有包管理器登记"), "npm registration without executable stays distinct from path evidence");
        Throws<InvalidOperationException>(() => service.CreatePlan(registration, Tool(registration, "codex"), ToolAction.Uninstall), "package-only evidence cannot enable executable management");
        r.Paths["codex"] = @"C:\Fake\npm\codex.cmd"; r.NpmPrefix = "relative";
        var invalidPrefix = Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "codex");
        Check(invalidPrefix.SourceManager == "" && invalidPrefix.PackageVersion == "1.0.0" && invalidPrefix.RegisteredSource.Contains("npm") && invalidPrefix.SourceEvidence.Contains("prefix 未确认"), "invalid npm prefix preserves registration while blocking source inference");
        r.NpmPrefix = @"C:\Fake\npm"; r.NpmSuccess = false;
        Check(Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "codex").SourceManager == "", "failed npm list not authoritative");
        r.NpmSuccess = true; r.Paths["amp"] = @"C:\Fake\npm\amp.cmd"; r.Packages["@sourcegraph/amp"] = "0.9.0";
        var legacy = await service.DetectAsync(EnvironmentTarget.Local, deep: true);
        Check(Tool(legacy, "amp").SourcePackage == "@sourcegraph/amp", "legacy Amp package detected explicitly");
        Throws<InvalidOperationException>(() => service.CreatePlan(legacy, Tool(legacy, "amp"), ToolAction.Update), "legacy package not silently migrated");
        r.Packages["@ampcode/cli"] = "1.0.0";
        Check(Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "amp").SourceManager == "来源冲突", "legacy and current package collision");
        r.Paths["uv"] = @"C:\Fake\uv.exe"; r.Paths["aider"] = @"C:\Fake\uvbin\aider.exe";
        var uv = await service.DetectAsync(EnvironmentTarget.Local, deep: true);
        Check(Tool(uv, "aider") is { SourceManager: "uv", SourcePackage: "aider-chat" }, "uv inventory plus tool bin root");
        r.Paths["aider"] = @"D:\other\aider.exe";
        Check(Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "aider").SourceManager == "来源冲突", "uv executable mismatch blocked");
        r.Paths["aider"] = @"C:\Fake\uvbin\nested\aider.exe";
        Check(Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "aider").SourceManager == "来源冲突", "uv nested path cannot establish executable ownership");
        r.Paths.Remove("aider");
        var uvRegistration = Tool(await service.DetectAsync(EnvironmentTarget.Local, deep: true), "aider");
        Check(uvRegistration.Executable.Length == 0 && uvRegistration.SourceManager == "来源冲突" && uvRegistration.RegisteredSource.Contains("uv"), "uv registration without executable cannot claim managed source");
        r.Paths["winget"] = @"C:\Fake\winget.exe"; r.Paths["code"] = @"C:\Fake\code.cmd";
        r.WingetOutput = "Git Git.Git 2.50.0 winget\n"; r.Extensions = "Continue.continue@1.2.3\n";
        var extra = await service.DetectAsync(EnvironmentTarget.Local, deep: true);
        Check(Tool(extra, "git").SourceText.Contains("产品匹配") && Tool(extra, "git").SourceEvidence.Contains("不证明"), "winget identity match does not promise PATH origin");
        Check(Tool(extra, "continue").SourceManager == "code" && Tool(extra, "cline").Presence == ToolPresence.NotFound, "extension inventory explicit default profile");
        Check(!ToolManagementService.IsCompletePathProbe("python\t/usr/bin/python\n", EnvironmentPlatform.Posix) && ToolManagementService.IsCompletePathProbe("WINKIT_PATH_DONE\n", EnvironmentPlatform.Posix), "POSIX completion sentinel required");
        Check(ToolManagementService.ParsePathProbe("python\t/usr/bin/python3\nWINKIT_PATH_DONE\n", EnvironmentPlatform.Posix)["python"] == "/usr/bin/python3", "POSIX parser bounded path format");
        Console.WriteLine("PASS: fake path/npm/uv/WinGet/extension provenance and incomplete probes");
    }
    private static async Task PlanGatesAsync()
    {
        var r = new FakeRunner(); var service = Service(r, "plans");
        var inventory = await service.DetectAsync(EnvironmentTarget.Local, deep: true); var codex = Tool(inventory, "codex");
        var plan = service.CreatePlan(inventory, codex, ToolAction.Update, "2.0.0");
        Check(plan.Preview.Contains("@openai/codex@2.0.0") && plan.Preview.Contains("本机 Windows"), "plan lists exact package version and target");
        var calls = r.Calls.Count;
        Check(!(await service.ExecuteAsync(plan, false)).Success && r.Calls.Count == calls, "unconfirmed plan runs nothing");
        Check(!(await service.ExecuteAsync(plan with { Summary = "forged" }, true)).Success && r.Calls.Count == calls, "cloned forged plan runs nothing");
        Check((await service.ExecuteAsync(plan, true)).Success && r.Mutations == 1, "issued confirmed plan revalidates then fake executes");
        var recheck = r.Calls.Skip(calls).Select(c => FakeRunner.Script(c)).Single(s => s.Contains("$items="));
        const string dataMarker = "FromBase64String('";
        var dataStart = recheck.IndexOf(dataMarker, StringComparison.Ordinal) + dataMarker.Length;
        var dataEnd = recheck.IndexOf("'", dataStart, StringComparison.Ordinal);
        using (var definitions = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(recheck[dataStart..dataEnd]))))
            Check(definitions.RootElement.EnumerateArray().Select(d => d.GetProperty("Id").GetString()).OrderBy(id => id).SequenceEqual(new[] { "codex", "npm" }), "single plan rechecks only its tool and original manager");
        Check(plan.Preview.Contains("更新") && plan.Preview.Contains("当前用户") && !plan.Preview.Contains(" · Update"), "plan action and scope use Chinese display labels");
        calls = r.Calls.Count;
        Check(!(await service.ExecuteAsync(plan, true)).Success && r.Calls.Count == calls && r.Mutations == 1, "plan single use");
        var stale = service.CreatePlan(inventory, codex, ToolAction.Update);
        r.Packages["@openai/codex"] = "9.0.0";
        Check(!(await service.ExecuteAsync(stale, true)).Success && r.Mutations == 1, "changed version cancels pending action");
        r.Packages["@openai/codex"] = "1.0.0";
        Throws<ArgumentException>(() => service.CreatePlan(inventory, codex, ToolAction.Update, "2;whoami"), "plan version injection rejected");
        Throws<InvalidOperationException>(() => service.CreatePlan(inventory, codex, ToolAction.Uninstall, "1.0.0"), "uninstall cannot pretend version selection");
        Throws<InvalidOperationException>(() => service.CreatePlan(inventory, codex, ToolAction.Update, scope: ToolScope.Machine), "npm no automatic elevation");
        Throws<InvalidOperationException>(() => service.CreatePlan(inventory, codex, ToolAction.Update, preferredManager: "winget"), "update cannot switch manager");
        Throws<InvalidOperationException>(() => service.CreatePlan(inventory, codex, ToolAction.Install), "do not install over unknown parallel origin");
        Throws<InvalidOperationException>(() => service.CreatePlan(inventory, Tool(inventory, "goose"), ToolAction.Install), "unverified product has no placeholder action");
        Throws<InvalidOperationException>(() => service.CreatePlan(inventory, Tool(inventory, "opencode"), ToolAction.Install), "OpenCode Windows official restriction");
        var posix = inventory with { Target = Ssh };
        Check(service.CreatePlan(posix, Tool(posix, "opencode"), ToolAction.Install).Commands.Single().Executable == "ssh.exe", "POSIX official package plan is real transport command");
        var install = service.CreatePlan(inventory, Tool(inventory, "gemini"), ToolAction.Install);
        Check(install.Summary.Contains("@google/gemini-cli@latest"), "verified absent product install command");
        r.ManagementResult = new(1, StandardError: "secret-output-must-not-leak");
        var failed = await service.ExecuteAsync(install, true);
        Check(!failed.Success && !failed.Message.Contains("secret-output"), "installer output not surfaced as secrets");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var count = r.Calls.Count;
        Check((await r.RunAsync(plan.Commands[0], cancelled.Token)).Cancelled && r.Calls.Count == count, "fake cancellation executes nothing");
        Console.WriteLine("PASS: confirmation, tampering, replay, stale provenance and real command plans via fake runner");
    }
    private static async Task TargetsAndRegistriesAsync()
    {
        var r = new FakeRunner(); var registry = Registry("targets"); var service = new EnvironmentTargetService(r, registry);
        registry.Save([Ssh]); Check(registry.Load().Single().State == EnvironmentState.Unknown, "registered endpoints load unconnected");
        Throws<ArgumentException>(() => registry.Save([Ssh, Ssh]), "duplicate endpoints rejected");
        Throws<ArgumentException>(() => registry.Save([Ssh with { Kind = EnvironmentTargetKind.Docker }]), "kind/channel mismatch rejected");
        Throws<ArgumentException>(() => registry.Save([Ssh with { Address = "user:password@host" }]), "password not persisted in endpoint");
        var wsl = new EnvironmentTarget("wsl:Fake", "Fake", EnvironmentTargetKind.Wsl, EnvironmentChannel.Wsl, EnvironmentPlatform.Posix, Instance: "Fake", State: EnvironmentState.Ready);
        r.RunningWsl = ""; r.Calls.Clear();
        Check((await service.CheckConnectionAsync(wsl)).State == EnvironmentState.NotRunning && r.Calls.All(c => !c.Arguments.Contains("--exec")), "stopped WSL never entered or started");
        r.RunningWsl = "Fake\n";
        Check((await service.CheckConnectionAsync(wsl with { State = EnvironmentState.NotRunning })).State == EnvironmentState.Ready, "manual detect can recheck previously stopped guest");
        var container = new EnvironmentTarget("docker:abc", "Fake container", EnvironmentTargetKind.Docker, EnvironmentChannel.Container, EnvironmentPlatform.Posix, Instance: "abc", Context: "fake-context", State: EnvironmentState.Ready);
        r.ContainerRunning = false; r.Calls.Clear();
        Check((await service.CheckConnectionAsync(container)).State == EnvironmentState.NotRunning && r.Calls.Count == 1 && r.Calls.Single().Arguments.Contains("inspect"), "stopped container inspect only");
        Check(r.Calls.Single().Arguments.Take(2).SequenceEqual(new[] { "--context", "fake-context" }), "container selected context retained");
        r.ContainerRunning = true; Check((await service.CheckConnectionAsync(container)).State == EnvironmentState.Ready, "running container supports explicit guest probe");
        r.Calls.Clear(); var discovered = await service.DiscoverAsync(includeVirtualMachines: false);
        Check(discovered.Any(t => t.Id == "local") && discovered.Any(t => t.Id == Ssh.Id), "discovery merges local and registered");
        Check(!r.Calls.Any(c => c.Executable.Contains("VBox") || FakeRunner.Script(c).Contains("Get-VM")), "VM host discovery opt-in");
        Check(!r.Calls.Any(c => c.Arguments.Any(a => a is "start" or "--exec" or "exec")), "enumeration never starts or enters guest");
        var paths = Paths("paths"); paths.Save([new("local", "venv", @"C:\project\.venv")]);
        Check(paths.Load().Single().ToolId == "venv", "registered project venv root persists");
        r.Calls.Clear(); await new ToolManagementService(r, service, paths).DetectAsync(EnvironmentTarget.Local);
        var pathScript = FakeRunner.Script(r.Calls.Single(c => FakeRunner.Script(c).Contains("$items=")));
        var encodedStart = pathScript.IndexOf("FromBase64String('", StringComparison.Ordinal) + "FromBase64String('".Length;
        var encodedEnd = pathScript.IndexOf("'", encodedStart, StringComparison.Ordinal);
        var known = Encoding.UTF8.GetString(Convert.FromBase64String(pathScript[encodedStart..encodedEnd]));
        Check(known.Contains("/.venv/pyvenv.cfg") && known.Contains("/venv/pyvenv.cfg") && known.Contains("/pyvenv.cfg"), "explicit project root probes finite conventional venv paths");
        Throws<ArgumentException>(() => paths.Save([new("local", "python", @"\\server\share\python.exe")]), "UNC path registration rejected");
        Throws<ArgumentException>(() => paths.Save([new("local", "python", "../python")]), "relative path rejected");
        Throws<ArgumentException>(() => paths.Save([new("local", "python", "//server/share/python.exe")]), "slash UNC path rejected");
        var corruptTargetsFile = Path.Combine(_root, "corrupt-targets.json");
        var corruptRegistry = new EnvironmentTargetRegistry(corruptTargetsFile);
        var validTarget = JsonSerializer.Serialize(Ssh);
        foreach (var damaged in new[] { "null", "[null]", "[" + validTarget + "," + validTarget + "]", "[" + validTarget.Replace("Fake guest", "") + "]", "[{\"Id\":null}]" })
        {
            File.WriteAllText(corruptTargetsFile, damaged);
            try { corruptRegistry.Load(); throw new InvalidOperationException("corrupt target fixture accepted"); }
            catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or InvalidDataException) { Check(true, "corrupt target rejected deterministically"); }
            Check(File.ReadAllText(corruptTargetsFile) == damaged, "corrupt target bytes preserved");
            var damagedService = new EnvironmentTargetService(r, corruptRegistry);
            Check((await damagedService.DiscoverAsync()).Any(t => t.Id == "registry-error" && t.Message.Contains("未覆盖")), "corrupt target gets explicit discovery error row");
        }
        var corruptPathsFile = Path.Combine(_root, "corrupt-paths.json"); var corruptPaths = new DevelopmentPathRegistry(corruptPathsFile);
        var validPath = JsonSerializer.Serialize(new RegisteredToolPath("local", "python", Path.Combine(_root, "python.exe")));
        foreach (var damaged in new[] { "null", "[null]", "[" + validPath + "," + validPath + "]", "[{\"TargetId\":\"local\",\"ToolId\":\"python\",\"Path\":null}]" })
        {
            File.WriteAllText(corruptPathsFile, damaged);
            try { corruptPaths.Load(); throw new InvalidOperationException("corrupt path fixture accepted"); }
            catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or InvalidDataException) { Check(true, "corrupt paths rejected deterministically"); }
            Check(File.ReadAllText(corruptPathsFile) == damaged, "corrupt path bytes preserved");
        }
        Throws<InvalidDataException>(() => paths.Save([new("local", "python", "/fixture/python"), new("local", "PYTHON", "/fixture/python2")]), "duplicate target/tool path blocked before save");
        Console.WriteLine("PASS: offline target discovery, state rechecks, corrupt metadata and registration boundaries");
    }
    private static async Task ConfigurationAsync()
    {
        var home = Path.Combine(_root, "home"); Directory.CreateDirectory(Path.Combine(home, ".claude"));
        var file = Path.Combine(home, ".claude", "settings.json"); var credential = Path.Combine(home, ".claude", ".credentials.json");
        const string original = "{\"enabled\":true,\"retries\":3,\"model\":\"private-model\",\"api_key\":\"sk-secret\",\"mcpServers\":{\"safe-server\":{\"command\":\"custom-secret-command\",\"args\":[\"--token\",\"secret-arg\"],\"env\":{\"TOKEN\":\"hidden-env\"}}},\"enabledPlugins\":{\"safe-plugin\":true}}";
        await File.WriteAllTextAsync(file, original); await File.WriteAllTextAsync(credential, "not-even-json: credential-must-not-be-read");
        var runner = new FakeRunner(); var configs = new AgentConfigService(runner, home);
        var inventory = await configs.ScanAsync(EnvironmentTarget.Local); var row = inventory.Items.Single(x => x.AgentId == "claude-settings");
        Check(row.McpServers.SequenceEqual(new[] { "safe-server" }) && row.Plugins.Contains("safe-plugin") && row.ContainsSensitiveData, "only MCP/plugin names and secret indicator");
        Check(!JsonSerializer.Serialize(inventory).Contains("sk-secret") && inventory.Items.Single(x => x.AgentId == "claude-auth").Message.Contains("未读取"), "credentials existence only and no values in inventory");
        var backup = Path.Combine(_root, "config-backup.json");
        Check(EnvironmentManagerViewModel.IsNewBackupPath(backup), "new backup path accepted before creation");
        await configs.CreateBackupAsync([row], backup);
        Check(!EnvironmentManagerViewModel.IsNewBackupPath(backup) && !EnvironmentManagerViewModel.IsNewBackupPath(_root), "existing file/directory rejected by backup dialog policy");
        var text = await File.ReadAllTextAsync(backup);
        Check(!new[] { "private-model", "sk-secret", "custom-secret-command", "secret-arg", "hidden-env", "credential-must-not-be-read" }.Any(text.Contains), "backup strips arbitrary string/array/env and credentials");
        Check(text.Contains("[WINKIT_REDACTED]") && text.Contains("safe-server"), "backup explicitly preserves structure not secret values");
        await ThrowsAsync<IOException>(() => configs.CreateBackupAsync([row], backup), "existing backup not overwritten");
        await ThrowsAsync<InvalidOperationException>(() => configs.CreateBackupAsync([inventory.Items.Single(x => x.AgentId == "claude-auth")], Path.Combine(_root, "credential-backup.json")), "credential cache backup blocked");
        await ThrowsAsync<InvalidDataException>(() => configs.RestoreAsync(backup, true), "restore requires preview receipt");
        var preview = await configs.DescribeBackupAsync(backup); Check(preview.Contains(file), "restore preview names actual destination");
        Check((await configs.RestoreAsync(backup, false)).Contains("未确认") && await File.ReadAllTextAsync(file) == original, "unconfirmed restore changes nothing");
        var current = JsonNode.Parse(original)!; current["enabled"] = false; current["retries"] = 8; current["model"] = "new-model"; current["api_key"] = "new-secret";
        await File.WriteAllTextAsync(file, current.ToJsonString()); await configs.RestoreAsync(backup, true);
        var restored = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        Check(restored["enabled"]!.GetValue<bool>() && restored["retries"]!.GetValue<int>() == 3, "typed preferences restored");
        Check(restored["model"]!.GetValue<string>() == "new-model" && restored["api_key"]!.GetValue<string>() == "new-secret", "current string and sensitive values preserved");
        Check(restored["mcpServers"]!["safe-server"]!["args"]![1]!.GetValue<string>() == "secret-arg", "hidden arrays preserved without positional merge");
        await configs.DescribeBackupAsync(backup); await File.AppendAllTextAsync(backup, " ");
        await ThrowsAsync<InvalidDataException>(() => configs.RestoreAsync(backup, true), "changed backup invalidates confirmation");
        Throws<InvalidDataException>(() => AgentConfigService.MergeRestore(null, JsonNode.Parse("{\"command\":\"unredacted\"}")), "hand-edited unredacted backup rejected");
        var metadata = AgentConfigService.InspectConfiguration("[mcp_servers.safe_server]\ncommand = \"secret-cmd\"\napi_key = \"secret\"");
        Check(metadata.Mcp.Contains("safe_server") && metadata.Sensitive, "TOML metadata only");
        await configs.ScanAsync(Ssh);
        await ThrowsAsync<InvalidOperationException>(() => configs.CreateBackupAsync([row], Path.Combine(_root, "stale-local.json")), "remote scan invalidates stale local backup authorization");
        Console.WriteLine("PASS: temporary-file config metadata, redaction, atomic merge and confirmation receipts");
    }
    private static void AutomaticMetadata()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        static TaskCompletionSource<bool> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner { VersionGate = Gate(), SourceGate = Gate() };
        var busy = new List<bool>();
        using var vm = new EnvironmentManagerViewModel(_ => { }, busy.Add, runner, Registry("auto"), Paths("auto"), Path.Combine(_root, "autohome"));
        DetectedTool Codex() => vm.Tools.Single(x => x.Definition.Id == "codex");
        vm.OnActivated(); PumpUntil(() => vm.Tools.Count >= 70);
        Check(vm.IsWorking && Codex().Presence == ToolPresence.Installed && Codex().Version == "未查询版本", "discovered tools are visible before blocked metadata finishes");
        runner.SourceGate.SetResult(true); PumpUntil(() => Codex().SourceManager == "npm");
        Check(vm.IsWorking && Codex().Version == "未查询版本", "source enrichment does not wait for version commands");
        vm.SelectedTool = Codex(); runner.VersionGate.SetResult(true); PumpUntil(() => !vm.IsWorking);
        Console.WriteLine($"Initial activation: presence={Codex().Presence}; version={Codex().Version}; source={Codex().SourceManager}; commands={runner.Calls.Count}");
        Check(Codex().Version == "fixture-version" && Codex().SourceManager == "npm", "initial activation automatically enriches version and source without deep detect");
        Check(Codex().PackageVersion == "1.0.0" && Codex().VersionEvidence.Contains("可执行路径"), "executable version and registered package version remain independent");
        Check(vm.SelectedTool?.Definition.Id == "codex", "progressive replacement preserves selected tool");
        runner.VersionGate = null; runner.SourceGate = Gate();
        vm.Refresh(); PumpUntil(() => Codex().Version == "fixture-version");
        Check(vm.IsWorking && Codex().SourceManager.Length == 0, "normal refresh publishes version while source inventory is blocked");
        runner.SourceGate.SetResult(true); PumpUntil(() => !vm.IsWorking);
        Check(Codex().Version == "fixture-version" && Codex().SourceManager == "npm", "normal refresh automatically enriches version and source without deep detect");
        runner.SourceGate = null; runner.VersionResult = new(-1, TimedOut: true);
        vm.Refresh(); PumpUntil(() => !vm.IsWorking);
        Check(Codex().Presence == ToolPresence.Installed && Codex().Version == "版本未确认" && Codex().VersionEvidence.Contains("超时") && Codex().SourceManager == "npm", "version timeout preserves detected presence and independent source with explicit reason");
        runner.VersionResult = null; runner.NpmSuccess = false;
        vm.Refresh(); PumpUntil(() => !vm.IsWorking);
        Check(Codex().Presence == ToolPresence.Installed && Codex().Version == "fixture-version" && Codex().SourceManager.Length == 0 && Codex().SourceEvidence.Contains("命令返回"), "failed source inventory preserves presence and executable version with explicit reason");
        runner.NpmSuccess = true; vm.DeepDetectCommand.Execute(null); PumpUntil(() => !vm.IsWorking);
        Check(Codex().SourceManager == "npm", "deep detect remains an explicit metadata retry");
        runner.VersionGate = Gate(); runner.SourceGate = Gate();
        vm.Refresh(); PumpUntil(() => vm.Tools.Count >= 70 && Codex().Version == "未查询版本");
        vm.CancelCommand.Execute(null); PumpUntil(() => !vm.IsWorking);
        Check(runner.CancellationObserved && Codex().Presence == ToolPresence.Installed && Codex().VersionEvidence.Contains("取消") && Codex().SourceEvidence.Contains("取消"), "cancel keeps discoveries and marks incomplete fields explicitly");
        runner.VersionGate = Gate(); runner.SourceGate = null; runner.IgnoreMetadataCancellation = true;
        vm.Refresh(); PumpUntil(() => vm.Tools.Count >= 70 && Codex().SourceManager == "npm");
        vm.SelectedTarget = Ssh; runner.VersionGate.SetResult(true); PumpUntil(() => !vm.IsWorking);
        Check(vm.Tools.Count == 0 && vm.SelectedTarget == Ssh && !runner.Calls.Any(c => c.Executable == "ssh.exe"), "late metadata cannot repopulate switched target or auto-connect it");
        Check(busy.Count == 0 && runner.Mutations == 0, "automatic metadata never locks navigation or executes management mutations");
        Console.WriteLine("PASS: real ViewModel automatic metadata, progressive independent fields, retries, cancellation and stale target safety");
    }

    private static void ViewAndLifecycle()
    {
        var app = new Application();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        app.Resources.MergedDictionaries.Add(new() { Source = new Uri("/EnvironmentProbe;component/Themes/Colors.xaml", UriKind.Relative) });
        app.Resources.MergedDictionaries.Add(new() { Source = new Uri("/EnvironmentProbe;component/Themes/Controls.xaml", UriKind.Relative) });
        app.Resources["BoolToVis"] = new BoolToVisibilityConverter(); Motion.SuppressForVerification = true;
        var runner = new FakeRunner(); var busy = new List<bool>();
        using var vm = new EnvironmentManagerViewModel(_ => { }, busy.Add, runner, Registry("vm"), Paths("vm"), Path.Combine(_root, "vmhome"));
        Check(runner.Calls.IsEmpty && vm.Tools.Count == 0, "constructor performs no command scan");
        vm.OnActivated(); PumpUntil(() => !vm.IsWorking);
        Check(vm.Tools.Count >= 70 && runner.Calls.All(c => !c.Arguments.Contains("--exec") && c.Executable != "ssh.exe"), "first activation stays local while automatically enriching metadata");
        Check(busy.Count == 0, "read scan does not lock global navigation");
        vm.DeepDetectCommand.Execute(null); PumpUntil(() => !vm.IsWorking);
        vm.SelectedTool = vm.Tools.Single(x => x.Definition.Id == "codex");
        Check(vm.UpdateCommand.CanExecute(null), "provenance enables supported update preview");
        vm.UpdateCommand.Execute(null); Check(vm.ExecuteCommand.CanExecute(null), "valid preview enables explicit confirm action");
        vm.RequestedVersion = "2.0.0"; Check(!vm.ExecuteCommand.CanExecute(null), "version change invalidates preview");
        var view = new EnvironmentManagerView { DataContext = vm, Width = 1120, Height = 700, Background = (Brush)app.Resources["Brush.Window"] };
        var bindingErrors = new BindingErrors(); PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        view.Measure(new Size(1120, 700)); view.Arrange(new Rect(0, 0, 1120, 700)); view.UpdateLayout();
        runner.VersionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SourceGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Refresh(); PumpUntil(() => !vm.IsWorking || vm.Tools.Any(t => t.Definition.Id == "codex" && t.Version == "未查询版本"));
        Console.WriteLine($"Bound refresh: working={vm.IsWorking}; target={vm.SelectedTarget?.Id ?? "<null>"}; tools={vm.Tools.Count}; summary={vm.SummaryText}; error={vm.ErrorText}");
        var grid = Descendants<DataGrid>(view).Single();
        Check(vm.IsWorking && grid.IsEnabled && vm.SelectedTarget?.Id == EnvironmentTarget.Local.Id, "bound WPF view keeps discovered rows readable during metadata enrichment");
        vm.SelectedTool = vm.Tools.Single(t => t.Definition.Id == "codex");
        runner.SourceGate.SetResult(true); runner.VersionGate.SetResult(true); PumpUntil(() => !vm.IsWorking);
        Check(vm.SelectedTool is { Version: "fixture-version", SourceManager: "npm" } && vm.SelectedTarget?.Id == EnvironmentTarget.Local.Id, "bound WPF refresh preserves target and selected tool through progressive replacements");
        var tabs = Descendants<TabControl>(view).Single();
        foreach (var index in new[] { 0, 1, 2 }) { tabs.SelectedIndex = index; view.UpdateLayout(); Check(tabs.SelectedContent is not null, "tab content loaded with production resources"); }
        tabs.SelectedIndex = 0; view.UpdateLayout();
        Check(bindingErrors.Errors.Count == 0, "WPF runtime bindings resolve");
        PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingErrors);
        var bitmap = new RenderTargetBitmap(1120, 700, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
        var output = Path.Combine(AppContext.BaseDirectory, "environment-view-smoke.png");
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using (var stream = File.Create(output)) encoder.Save(stream);
        Console.WriteLine("WPF fake-data render: " + output);
        runner.BlockPathProbe = true; var probeCalls = runner.Calls.Count; vm.DetectCommand.Execute(null);
        PumpUntil(() => runner.Calls.Count >= probeCalls + 2); vm.OnDeactivated(); PumpUntil(() => !vm.IsWorking);
        Check(runner.CancellationObserved && vm.SummaryText.Contains("取消"), "deactivation cancels active read without absence inference");
        var before = runner.Calls.Count; vm.SelectedTarget = Ssh;
        Check(vm.Tools.Count == 0 && runner.Calls.Count == before && !vm.ExecuteCommand.CanExecute(null), "switch target invalidates plan without auto connection");
        vm.OnDeactivated(); vm.Dispose(); Check(!vm.CanEdit, "disposed module cannot run commands");
        app.Shutdown(); Console.WriteLine("PASS: STA ViewModel lifecycle and three-tab production-themed WPF render");
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        { var child = VisualTreeHelper.GetChild(root, i); if (child is T value) yield return value; foreach (var nested in Descendants<T>(child)) yield return nested; }
    }
    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame(); var deadline = DateTime.UtcNow.AddSeconds(10);
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (done() || DateTime.UtcNow > deadline) frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame); timer.Stop(); Check(done(), "async ViewModel finished within bound");
    }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Errors { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrWhiteSpace(message)) Errors.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
    private sealed class FakeRunner : IEnvironmentCommandRunner
    {
        public ConcurrentQueue<EnvironmentCommand> Calls { get; } = new();
        public Dictionary<string, string> Paths { get; } = new() { ["npm"] = @"C:\Fake\npm\npm.cmd", ["codex"] = @"C:\Fake\npm\codex.cmd" };
        public Dictionary<string, string> Packages { get; } = new() { ["@openai/codex"] = "1.0.0" };
        public string NpmPrefix { get; set; } = @"C:\Fake\npm";
        public bool NpmSuccess { get; set; } = true;
        public string? ProbeOutput { get; set; }
        public bool ProbeTruncated { get; set; }
        public string WingetOutput { get; set; } = "";
        public string Extensions { get; set; } = "";
        public string RunningWsl { get; set; } = "Fake\n";
        public bool ContainerRunning { get; set; } = true;
        public int Mutations { get; private set; }
        public bool BlockPathProbe { get; set; }
        public bool CancellationObserved { get; private set; }
        public TaskCompletionSource<bool>? VersionGate { get; set; }
        public TaskCompletionSource<bool>? SourceGate { get; set; }
        public bool IgnoreMetadataCancellation { get; set; }
        public EnvironmentCommandResult? VersionResult { get; set; }
        public EnvironmentCommandResult ManagementResult { get; set; } = new(0);
        public async Task<EnvironmentCommandResult> RunAsync(EnvironmentCommand command, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return new(-1, Cancelled: true);
            Calls.Enqueue(command); var script = Script(command); EnvironmentCommandResult result;
            var versionQuery = script.Contains("'--version'") || script.Contains("'-version'") || script.Contains("'version'");
            var metadataGate = versionQuery ? VersionGate : script.Contains("'ls' '--global'") ? SourceGate : null;
            if (metadataGate is not null)
            {
                try { await metadataGate.Task.WaitAsync(IgnoreMetadataCancellation ? CancellationToken.None : cancellationToken); }
                catch (OperationCanceledException) { CancellationObserved = true; return new(-1, Cancelled: true); }
            }
            if (BlockPathProbe && script.Contains("$items="))
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) { CancellationObserved = true; return new(-1, Cancelled: true); }
            }
            if (command.Executable == "wsl.exe" && command.Arguments.Contains("--list")) result = new(0, command.Arguments.Contains("--running") ? RunningWsl : "Fake\n");
            else if (command.Arguments.Contains("inspect")) result = new(0, ContainerRunning ? "true" : "false");
            else if (command.Arguments.Contains("ps")) result = new(0, "{\"ID\":\"abc\",\"Names\":\"Fake container\",\"State\":\"running\"}\n");
            else if (command.Arguments.Contains("info")) result = new(0, "linux");
            else if (script.Contains("WINKIT_READY")) result = new(0, "WINKIT_READY");
            else if (script.Contains("$items=")) result = new(0, ProbeOutput ?? JsonSerializer.Serialize(Paths.Select(x => new { Id = x.Key, Path = x.Value })), Truncated: ProbeTruncated);
            else if (script.Contains("'ls' '--global'")) result = new(NpmSuccess ? 0 : 1, JsonSerializer.Serialize(new { dependencies = Packages.ToDictionary(x => x.Key, x => new { version = x.Value }) }));
            else if (script.Contains("'prefix' '--global'")) result = new(0, NpmPrefix);
            else if (script.Contains("'tool' 'list'")) result = new(0, "aider-chat v0.80.0\n- aider\n");
            else if (script.Contains("'tool' 'dir' '--bin'")) result = new(0, @"C:\Fake\uvbin");
            else if (script.Contains("'list' '--disable-interactivity'")) result = new(0, WingetOutput);
            else if (script.Contains("'--list-extensions'")) result = new(0, Extensions);
            else if (script.Contains("'install'") || script.Contains("'uninstall'") || script.Contains("'upgrade'")) { Mutations++; result = ManagementResult; }
            else if (script.Contains("'--version'") || script.Contains("'-version'") || script.Contains("'version'")) result = VersionResult ?? new(0, "fixture-version");
            else if (script.Contains("python3 -c")) result = new(0, "[]");
            else throw new InvalidOperationException("Unexpected fake command: " + command.Preview);
            return result;
        }
        public static string Script(EnvironmentCommand command, bool unwrapRemote = true)
        {
            var index = command.Arguments.ToList().IndexOf("-EncodedCommand");
            var script = index >= 0 ? Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[index + 1])) : command.Arguments.LastOrDefault() ?? "";
            if (unwrapRemote && script.StartsWith("$ErrorActionPreference='Stop';$winKitResultCount=0;", StringComparison.Ordinal))
            {
                const string marker = "FromBase64String('";
                var start = script.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
                var end = script.IndexOf("'", start, StringComparison.Ordinal);
                return Encoding.Unicode.GetString(Convert.FromBase64String(script[start..end]));
            }
            return script;
        }
    }
}
