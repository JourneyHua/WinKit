using System.Text;
using System.Text.Json;
using WinKit.Services;

internal static partial class Program
{
    private static int Assertions;
    private static readonly List<object> Results = [];
    private static readonly Dictionary<string, string> Scripts = new(StringComparer.Ordinal);
    private static readonly DateTimeOffset Epoch = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
    private const string ConfigPath = @"C:\ProbeOnly\frpc.toml";
    private const string FrpcPath = @"C:\ProbeOnly\frpc.exe";
    private static readonly byte[] Binary = Encoding.UTF8.GetBytes("fake-executable-never-launched");
    private const string Toml = "serverAddr = 'example.invalid'\r\nserverPort = 7000\r\nwebServer.addr = '127.0.0.1'\r\nwebServer.port = 7400\r\n\r\n[[proxies]]\r\nname = 'alpha'\r\ntype = 'tcp'\r\nlocalIP = '127.0.0.1'\r\nlocalPort = 8080\r\nremotePort = 18080\r\n\r\n[[proxies]]\r\nname = 'beta'\r\ntype = 'udp'\r\nlocalPort = 5353\r\nremotePort = 15353\r\n";
    public static async Task<int> Main()
    {
        Console.WriteLine("RemediationProbe: production source; fake runner, memory files/store, fake clock/elevation only. No real firewall, service, frp or host collection.");
        await Group("IP parsing and protection", IpSafety);
        await Group("Own-only firewall scripts and encoded task", FirewallScripts);
        await Group("Explicit consent, provenance, expiry, single use and execution privilege", ConsentAndPlans);
        await Group("IP execution revalidation and storage-before-mutation", IpExecution);
        await Group("Service target protection and identity revalidation", ServiceSafety);
        await Group("Service operation and identity-safe recovery", ServiceRecovery);
        await Group("Strict TOML byte-preserving edit and unsupported formats", TomlSafety);
        await Group("Exact frp process/config/listener/version identity", FrpIdentity);
        await Group("Official frpc 0.61.1 tables and malformed status refusal", FrpStatusSafety);
        await Group("Pre-cancelled command refuses before attempting process start", PreCancelledCommand);
        await Group("Bounded output and fail-closed truncation at every command boundary", OutputTruncation);
        await Group("frp target-only reload and byte-perfect recovery", FrpLifecycle);
        await Group("frp external modification and partial failure retain recovery", FrpConflicts);
        await Group("Viewmodel local reads and balanced global write busy", ViewModelBusy);
        await Group("R15 isolated recovery-file failures and visible partial summary", RecoveryReadIsolation);
        await Group("Newest recovery records and completed-only retention", RecoveryRetention);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../.."));
        var artifacts = Path.Combine(root, "artifacts"); Directory.CreateDirectory(artifacts);
        var failed = Results.Count(result => JsonSerializer.Serialize(result).Contains("\"passed\":false", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(artifacts, "latest-summary.json"), JsonSerializer.Serialize(new { mode = "pure-fake; no host modification or collection", assertions = Assertions, passed = Results.Count - failed, failed, results = Results }, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(artifacts, "script-syntax-input.json"), JsonSerializer.Serialize(Scripts));
        Console.WriteLine($"RESULT {Results.Count - failed}/{Results.Count} groups passed; {Assertions} assertions");
        return failed == 0 ? 0 : 1;
    }
    private static void Check(bool value, string message) { Assertions++; if (!value) throw new InvalidOperationException(message); }
    private static void Throws<T>(Action action) where T : Exception { Assertions++; try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static async Task Group(string name, Func<Task> action)
    {
        try { await action(); Results.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { Results.Add(new { name, passed = false, error = ex.ToString() }); Console.WriteLine("FAIL " + name + ": " + ex); }
    }
    private static Task IpSafety()
    {
        foreach (var value in new[] { "", "127.0.0.1", "::1", "::", "0.0.0.0", "255.255.255.255", "224.1.2.3", "169.254.0.1", "fe80::1", "ff02::1", "10.0.0.1/32", "10.0.0.1%2", "10.0.0.1 ", "127.1", "0177.0.0.1", "1.2.3", "::ffff:127.0.0.1", "::192.0.2.4", "1.2.3.4;Write-Host oops" }) Check(RemediationSafety.ParseSourceIp(value) is null, "reject " + value);
        foreach (var value in new[] { "8.8.8.8", "192.0.2.4", "2001:db8::4", "fd00::4", "::ffff:8.8.8.8" }) Check(RemediationSafety.ParseSourceIp(value) is not null, "accept " + value);
        Check(RemediationSafety.IpProtectionReason("192.0.2.4", ["::ffff:192.0.2.4"], [], []) is not null, "mapped local protected");
        Check(RemediationSafety.IpProtectionReason("192.0.2.4", [], ["192.0.2.4"], []) is not null, "established protected");
        Check(RemediationSafety.IpProtectionReason("192.0.2.4", [], [], ["192.0.2.4"]) is not null, "management protected");
        Throws<ArgumentOutOfRangeException>(() => RemediationSafety.ValidateDuration(TimeSpan.FromSeconds(59)));
        Throws<ArgumentOutOfRangeException>(() => RemediationSafety.ValidateDuration(TimeSpan.FromHours(25)));
        return Task.CompletedTask;
    }
    private static Task FirewallScripts()
    {
        const string id = "00112233445566778899aabbccddeeff";
        var add = RemediationSafety.AddTemporaryBlockScript(id, "192.0.2.4", Epoch.AddMinutes(15));
        var recover = RemediationSafety.RemoveOwnRuleScript(id, "192.0.2.4", Epoch.AddMinutes(15));
        var expiry = RemediationSafety.ExpiryScript(id, "192.0.2.4", Epoch.AddMinutes(15));
        Scripts["add-ip"] = add; Scripts["recover-ip"] = recover; Scripts["expiry"] = expiry;
        Check(add.IndexOf("Register-ScheduledTask", StringComparison.Ordinal) < add.IndexOf("New-NetFirewallRule", StringComparison.Ordinal), "expiry created before block");
        foreach (var token in new[] { "-EncodedCommand", "-User 'SYSTEM'", "-AtStartup", "StartWhenAvailable", "-PolicyStore ActiveStore", "RemoteAddress", "Local or established peer protected" }) Check(add.Contains(token), token);
        foreach (var script in new[] { recover, expiry })
        {
            foreach (var token in new[] { "WinKit.ManualBlock.", "WinKit.ManualExpiry.", "Ownership mismatch", "Task ownership mismatch", "RemoteAddress" })
                Check(script.Contains(token), "own cleanup " + token);
            Check(!script.Contains("-Group 'WinKit.ManualRemediation' | Remove", StringComparison.Ordinal), "no group-wide removal");
        }
        Check(recover.Contains("Task changed"), "manual recovery checks exact encoded task");
        var managed = RemediationSafety.AddTemporaryBlockScript(id, "192.0.2.4", Epoch.AddMinutes(15), ["198.51.100.8", "2001:db8::8"]);
        Scripts["add-ip-with-management"] = managed;
        foreach (var token in new[] { "Get-NetFirewallProfile", "$profiles.Count -ne 3", "Firewall disabled", "$env:SSH_CLIENT", "$env:SSH_CONNECTION", "198.51.100.8", "2001:db8::8", "@($locals)+@($peers)+@($management)" })
            Check(managed.Contains(token, StringComparison.Ordinal), "execution-point firewall/management protection " + token);
        Check(managed.IndexOf("Firewall disabled", StringComparison.Ordinal) < managed.IndexOf("Register-ScheduledTask", StringComparison.Ordinal)
            && managed.IndexOf("Local or established peer protected", StringComparison.Ordinal) < managed.IndexOf("Register-ScheduledTask", StringComparison.Ordinal), "all source/profile guards precede task and firewall mutation");
        Throws<ArgumentException>(() => RemediationSafety.AddTemporaryBlockScript(id, "192.0.2.4", Epoch, ["bad;source"]));
        Throws<ArgumentException>(() => RemediationSafety.RuleName("*"));
        Throws<ArgumentException>(() => RemediationSafety.AddTemporaryBlockScript(id, "127.0.0.1", Epoch));
        return Task.CompletedTask;
    }
    private static async Task ConsentAndPlans()
    {
        var rig = new Rig(); var plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15));
        Check(plan.CanExecute && rig.Runner.Mutations == 0 && rig.Store.Saves == 0, "preview read-only");
        Check((await rig.Service.ExecuteAsync(plan, false)).State == RemediationState.Conflict && rig.Runner.Mutations == 0, "consent required");
        var forged = new RemediationPlan { Id = plan.Id, Kind = plan.Kind, State = plan.State, CreatedAt = plan.CreatedAt, Target = plan.Target };
        Check((await rig.Service.ExecuteAsync(forged, true)).State == RemediationState.Conflict && rig.Runner.Mutations == 0, "forged plan rejected");
        rig.Now = Epoch.AddMinutes(6);
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Conflict && rig.Runner.Mutations == 0, "expired plan rejected");
        rig = new Rig(); plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15)); rig.Admin = false;
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.RequiresAdministrator && rig.Runner.Mutations == 0, "privilege rechecked");
        var ordinary = new Rig { Admin = false }; plan = await ordinary.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15));
        Check(plan.State == RemediationState.RequiresAdministrator && !plan.CanExecute && ordinary.Runner.Mutations == 0, "non-admin explicit state");
        rig = new Rig(); plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15));
        Check((await rig.Service.ExecuteAsync(plan, true)).Success, "valid manual action");
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Conflict && rig.Runner.Mutations == 1, "single use");
        Check((await rig.Service.ExecuteRecoveryAsync(await rig.Service.PreviewIpBlockAsync("192.0.2.5", TimeSpan.FromMinutes(15)), true)).State == RemediationState.Conflict, "cannot execute ordinary plan as recovery");
    }
    private static async Task IpExecution()
    {
        var rig = new Rig(); var plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15));
        rig.Runner.Ip.EstablishedPeers = ["192.0.2.4"];
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.ProtectedTarget && rig.Runner.Mutations == 0 && rig.Store.Saves == 0, "peer change refuses before record/mutation");
        foreach (var change in new (string Name, Action<RemediationIpContext> Apply, RemediationState State)[]
        {
            ("firewall profile disabled", context => context.FirewallEnabled = false, RemediationState.Unsupported),
            ("management source appeared", context => context.ManagementPeers = ["192.0.2.4"], RemediationState.ProtectedTarget),
            ("local source appeared", context => context.LocalAddresses = ["192.0.2.4"], RemediationState.ProtectedTarget),
            ("local evidence disappeared", context => context.LocalAddresses = [], RemediationState.Unsupported)
        })
        {
            rig = new Rig(); plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15));
            Check(plan.CanExecute, "valid IP preview before " + change.Name); change.Apply(rig.Runner.Ip);
            Check((await rig.Service.ExecuteAsync(plan, true)).State == change.State && rig.Runner.Mutations == 0 && rig.Store.Saves == 0, "execution rechecks " + change.Name);
        }
        rig = new Rig(); rig.Runner.Ip.FirewallEnabled = false;
        Check((await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15))).State == RemediationState.Unsupported, "firewall disabled unsupported");
        rig = new Rig(); plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15), ["192.0.2.4"]);
        Check(plan.State == RemediationState.ProtectedTarget && rig.Runner.Mutations == 0, "declared management protected");
        rig = new Rig(); plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15)); rig.Store.FailSave = true;
        Check(!(await rig.Service.ExecuteAsync(plan, true)).Success && rig.Runner.Mutations == 0, "storage failure prevents mutation");
        rig = new Rig(); plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15));
        Check((await rig.Service.ExecuteAsync(plan, true)).Success && rig.Store.Records.Count == 1, "durable record for own block");
        var record = rig.Store.Records.Values.Single(); var recover = await rig.Service.PreviewRecoveryAsync(record);
        Check(recover.CanExecute && recover.IsRecovery && rig.Runner.Mutations == 1, "recovery preview read-only");
        Check((await rig.Service.ExecuteRecoveryAsync(recover, true)).State == RemediationState.Recovered && rig.Runner.Mutations == 2, "own block recovery");
        rig = new Rig(); plan = await rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15)); rig.Runner.FailOperation = "apply-ip";
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.RecoveryRequired && rig.Store.Records.Values.Single().CanRecover, "partial apply remains recoverable");
    }
    private static async Task ServiceSafety()
    {
        foreach (var name in new[] { "RpcSs", "MpsSvc", "WinRM", "TermService", "sshd", "Dhcp", "WinDefend", "AnyDesk", "frpc", "DeepSeekHarness" }) Check(RemediationSafety.IsProtectedService(name, @"C:\Vendor\agent.exe"), "protected service " + name);
        foreach (var name in new[] { "*", "Vendor Agent", "x';Stop-Service y", "" }) Check(!RemediationSafety.IsSafeServiceName(name), "unsafe name " + name);
        var rig = new Rig(); var plan = await rig.Service.PreviewServiceAsync("RpcSs", false); Check(!plan.CanExecute && rig.Runner.Mutations == 0, "protected service refuses");
        rig = new Rig(); rig.Runner.Svc.RunningDependents = ["child"]; Check((await rig.Service.PreviewServiceAsync("VendorAgent", false)).State == RemediationState.ProtectedTarget, "dependents protected");
        rig = new Rig(); rig.Runner.Svc.ServiceType = "Share Process"; Check((await rig.Service.PreviewServiceAsync("VendorAgent", false)).State == RemediationState.ProtectedTarget, "shared host protected");
        foreach (var change in UnsafeServiceChanges())
        {
            rig = new Rig(); change.Apply(rig.Runner.Svc);
            Check((await rig.Service.PreviewServiceAsync("VendorAgent", false)).State == RemediationState.ProtectedTarget
                && rig.Runner.Mutations == 0 && rig.Store.Saves == 0, "preview refuses " + change.Name);
            rig = new Rig(); plan = await rig.Service.PreviewServiceAsync("VendorAgent", false);
            Check(plan.CanExecute, "valid service preview before " + change.Name); change.Apply(rig.Runner.Svc);
            Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.ProtectedTarget
                && rig.Runner.Mutations == 0 && rig.Store.Saves == 0, "execution rechecks " + change.Name);
        }
        rig = new Rig(); plan = await rig.Service.PreviewServiceAsync("VendorAgent", false); rig.Runner.Svc.StartTicks++;
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Conflict && rig.Runner.Mutations == 0, "PID/birth change refuses");
        rig = new Rig(); plan = await rig.Service.PreviewServiceAsync("VendorAgent", true); rig.Runner.Svc.BinaryHash = new string('B', 64);
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Conflict && rig.Runner.Mutations == 0, "binary change refuses");
    }
    private static (string Name, Action<RemediationServiceIdentity> Apply)[] UnsafeServiceChanges() =>
    [
        ("LaunchProtected=1", service => service.LaunchProtected = 1),
        ("LaunchProtected=2", service => service.LaunchProtected = 2),
        ("LaunchProtected=3", service => service.LaunchProtected = 3),
        ("missing process image", service => service.ProcessExecutable = ""),
        ("relative process image", service => service.ProcessExecutable = "agent.exe"),
        ("different process image", service => service.ProcessExecutable = @"C:\Other\agent.exe"),
        ("unknown process service count", service => service.ServicesOnProcess = 0),
        ("multiple services on own-process PID", service => service.ServicesOnProcess = 2),
        ("current application process", service => service.ProcessId = Environment.ProcessId)
    ];
    private static async Task ServiceRecovery()
    {
        var rig = new Rig(); var plan = await rig.Service.PreviewServiceAsync("VendorAgent", false);
        Check(plan.CanExecute && rig.Runner.Mutations == 0, "stop preview");
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Applied && rig.Runner.Svc.State == "Stopped", "stop exact service");
        Check(rig.Runner.Svc.ProcessId == 0 && rig.Runner.Svc.StartTicks == 0 && rig.Runner.Svc.ProcessExecutable == "" && rig.Runner.Svc.ServicesOnProcess == 0, "stopped fake clears process identity");
        var record = rig.Store.Records.Values.Single(); var recovery = await rig.Service.PreviewRecoveryAsync(record);
        Check(recovery.CanExecute && rig.Runner.Mutations == 1, "service recovery preview");
        Check((await rig.Service.ExecuteRecoveryAsync(recovery, true)).State == RemediationState.Recovered && rig.Runner.Svc.State == "Running", "restart original service");
        Check(rig.Runner.Svc.ProcessExecutable == rig.Runner.Svc.Executable && rig.Runner.Svc.ServicesOnProcess == 1 && rig.Runner.Svc.ProcessId > 0 && rig.Runner.Svc.StartTicks > 0, "recovered fake restores own-process image and identity");
        foreach (var token in new[] { "LaunchProtected -ne 0", "Reparse executable unsupported", "$p.ExecutablePath -ine", ").Count -ne 1", "Process identity changed" })
            Check(Scripts["apply-service"].Contains(token, StringComparison.Ordinal), "mutation script independently guards " + token);
        Check(Scripts["recover-service"].Contains("LaunchProtected -ne 0", StringComparison.Ordinal), "stopped recovery independently guards launch protection");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(Scripts["apply-service"], @"\b(?:Stop|Start|Restart)-Service\b[^;]*-Force\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) && !Scripts["apply-service"].Contains("Stop-Process", StringComparison.OrdinalIgnoreCase), "no force service operation or host kill");
        rig = new Rig(); plan = await rig.Service.PreviewServiceAsync("VendorAgent", true); Check((await rig.Service.ExecuteAsync(plan, true)).Success, "restart exact service");
        record = rig.Store.Records.Values.Single(); rig.Runner.Svc.PathName = @"C:\Other\agent.exe";
        Check((await rig.Service.PreviewRecoveryAsync(record)).State == RemediationState.Conflict, "changed service cannot be recovered");
        foreach (var change in UnsafeServiceChanges())
        {
            rig = new Rig(); plan = await rig.Service.PreviewServiceAsync("VendorAgent", true);
            Check((await rig.Service.ExecuteAsync(plan, true)).Success, "restart before recovery protection " + change.Name);
            record = rig.Store.Records.Values.Single(); change.Apply(rig.Runner.Svc);
            Check((await rig.Service.PreviewRecoveryAsync(record)).State == RemediationState.ProtectedTarget && rig.Runner.Mutations == 1, "recovery preview refuses " + change.Name);
            rig = new Rig(); plan = await rig.Service.PreviewServiceAsync("VendorAgent", true); await rig.Service.ExecuteAsync(plan, true);
            record = rig.Store.Records.Values.Single(); recovery = await rig.Service.PreviewRecoveryAsync(record);
            Check(recovery.CanExecute, "valid recovery preview before " + change.Name); change.Apply(rig.Runner.Svc);
            Check((await rig.Service.ExecuteRecoveryAsync(recovery, true)).State == RemediationState.ProtectedTarget && rig.Runner.Mutations == 1, "recovery execution rechecks " + change.Name);
        }
    }
    private static Task TomlSafety()
    {
        var original = new byte[] { 0xef, 0xbb, 0xbf }.Concat(Encoding.UTF8.GetBytes(Toml)).ToArray();
        var edit = RemediationFrpToml.Plan(original, "alpha"); var changed = Encoding.UTF8.GetString(edit.Changed);
        Check(edit.Original.SequenceEqual(original) && edit.AdminPort == 7400 && edit.TunnelNames.Count == 2, "plan exact bytes and identity");
        Check(changed.StartsWith('\ufeff') && !changed.Contains("name = 'alpha'") && changed.Contains(Toml[Toml.IndexOf("[[proxies]]\r\nname = 'beta'", StringComparison.Ordinal)..], StringComparison.Ordinal), "BOM/newlines/other target preserved");
        foreach (var text in new[] { "[common]\nserver_addr=abc", Toml + "[[visitors]]\nname='v'\n", Toml.Replace("webServer.addr = '127.0.0.1'", "webServer.addr = '0.0.0.0'"), "includes = ['other.toml']\n" + Toml, "start = ['alpha']\n" + Toml, "user = 'prefix'\n" + Toml, Toml.Replace("name = 'beta'", "name = 'alpha'"), Toml + "[proxies.transport]\nuseEncryption = true\n", Toml.Replace("localPort = 8080", "localPort = {{ .Envs.PORT }}") }) Throws<InvalidDataException>(() => RemediationFrpToml.Plan(Encoding.UTF8.GetBytes(text), "alpha"));
        Check(RemediationSafety.MatchesFrpCommandLine('"' + FrpcPath + "\" -c \"" + ConfigPath + '"', ConfigPath), "exact config commandline");
        foreach (var command in new[] { '"' + FrpcPath + "\" -c relative.toml", '"' + FrpcPath + "\" -c \"" + ConfigPath + "\" --config C:\\Other.toml", '"' + FrpcPath + "\" -c \"" + ConfigPath + "\" --user prefix", '"' + FrpcPath + "\" -c \"" + ConfigPath + "\" --log-level debug", '"' + FrpcPath + "\" -c \"" + ConfigPath }) Check(!RemediationSafety.MatchesFrpCommandLine(command, ConfigPath), "ambiguous config refused");
        return Task.CompletedTask;
    }
    private static async Task FrpIdentity()
    {
        var rig = new Rig(); var plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"); Check(plan.CanExecute && rig.Runner.Mutations == 0 && rig.Files.Writes == 0 && rig.Store.Saves == 0, "frp preview readonly");
        rig = new Rig(); rig.Runner.Frp.ListenerOwner = 9999; Check((await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")).State == RemediationState.Unsupported, "listener owner");
        rig = new Rig(); rig.Runner.Frp.ListenerAddress = "0.0.0.0"; Check(!(await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")).CanExecute, "loopback only");
        rig = new Rig(); rig.Runner.Frp.MatchingInstances = 2; Check(!(await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")).CanExecute, "duplicate instance");
        rig = new Rig(); rig.Runner.Version = "0.60.0"; Check(!(await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")).CanExecute, "unknown CLI version");
        rig = new Rig(); rig.Runner.Frp.CommandLine = '"' + FrpcPath + "\" -c C:\\Other.toml"; Check(!(await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")).CanExecute, "wrong config");
        rig = new Rig(); rig.Runner.Status = new() { ["alpha"] = "running" }; Check(!(await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")).CanExecute, "other proxy missing");
        rig = new Rig(); Check(!(await rig.Service.PreviewFrpAsync(@"C:\ProbeOnly\frpc.ini", 4242, "alpha")).CanExecute && rig.Runner.Calls.Count == 0, "INI explicit unsupported");
    }
    private static string StatusTable(string type, params string[][] rows)
    {
        string[] headers = ["Name", "Status", "LocalAddr", "Plugin", "RemoteAddr", "Error"];
        var widths = headers.Select((header, index) => Math.Max(header.Length, rows.Max(row => row[index].Length)) + 2).ToArray();
        var text = new StringBuilder().AppendLine(type);
        foreach (var row in new[] { headers }.Concat(rows))
        {
            for (var index = 0; index < headers.Length; index++) text.Append(row[index].PadRight(widths[index]));
            text.AppendLine();
        }
        return text.AppendLine().ToString();
    }
    private static async Task FrpStatusSafety()
    {
        // Literal fixture follows frpc v0.61.1 + rodaine/table v1.2.0 (two-space padding, empty plugin/error).
        const string header = "Name   " + "Status   " + "LocalAddr    " + "Plugin  " + "RemoteAddr  " + "Error  ";
        const string row = "alpha  " + "running  " + "127.0.0.1:1  " + "        " + ":2          " + "       ";
        const string valid = "Proxy Status...\n\nTCP\n" + header + "\n" + row + "\n\n";
        var parsed = RemediationSafety.ParseFrpStatus(valid);
        Check(parsed.Count == 1 && parsed["alpha"] == "running", "official aligned six-column table with empty cells");
        Check(RemediationSafety.ParseFrpStatus("Proxy Status...\r\n\r\n").Count == 0, "official empty status allows final tunnel removal verification");
        Check(RemediationSafety.ParseFrpStatus(valid.Replace("\n", "\r\n", StringComparison.Ordinal))["alpha"] == "running", "Windows CRLF status");
        var plugin = "Proxy Status...\n\n" + StatusTable("TCP", ["alpha", "running", "", "http_proxy", ":2", ""]);
        Check(RemediationSafety.ParseFrpStatus(plugin)["alpha"] == "running", "official plugin row can have empty LocalAddr");
        var wide = "Proxy Status...\n\n" + StatusTable("TCP", ["long_name.with-dashes", "running", "127.0.0.1:8080", "", "[2001:db8::1]:18080", ""]);
        Check(RemediationSafety.ParseFrpStatus(wide).ContainsKey("long_name.with-dashes"), "column widths expand with data");
        var malformed = new (string Name, string Output)[]
        {
            ("empty output", ""),
            ("missing banner", "TCP\n" + header + "\n" + row + "\n"),
            ("wrong banner", valid.Replace("Proxy Status...", "Proxy Status", StringComparison.Ordinal)),
            ("missing section", "Proxy Status...\n" + header + "\n" + row + "\n"),
            ("missing header", "Proxy Status...\nTCP\n" + row + "\n"),
            ("wrong header", valid.Replace("LocalAddr", "LocalHost", StringComparison.Ordinal)),
            ("extra type column", valid.Replace("Name   Status", "Name Type Status", StringComparison.Ordinal)),
            ("repeated header", valid + header + "\n"),
            ("empty section", "Proxy Status...\nTCP\n" + header + "\n"),
            ("dangling section", valid + "UDP\n"),
            ("section changes before row", "Proxy Status...\nTCP\n" + header + "\nUDP\n" + header + "\n" + row + "\n"),
            ("duplicate section", valid + "TCP\n" + header + "\n" + row + "\n"),
            ("duplicate tunnel", valid + row + "\n"),
            ("cross-type duplicate tunnel", valid + "UDP\n" + header + "\n" + row + "\n"),
            ("unsupported HTTP section", valid + "HTTP\n" + header + "\n" + row + "\n"),
            ("not running", valid.Replace("running", "stopped", StringComparison.Ordinal)),
            ("missing status", "Proxy Status...\nTCP\n" + header + "\nalpha\n"),
            ("truncated row after running", "Proxy Status...\nTCP\n" + header + "\nalpha running\n"),
            ("truncated padded row", valid.Replace(row, row[..^1], StringComparison.Ordinal)),
            ("unexpected diagnostic", valid + "warning running\n"),
            ("running row with error", "Proxy Status...\n" + StatusTable("TCP", ["alpha", "running", "127.0.0.1:1", "", ":2", "unconfirmed"])),
            ("control characters", valid.Replace("alpha", "al\u001bpha", StringComparison.Ordinal))
        };
        foreach (var item in malformed)
        {
            Throws<InvalidDataException>(() => RemediationSafety.ParseFrpStatus(item.Output));
            var rig = new Rig(); rig.Runner.StatusOutput = item.Output;
            Check(!(await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")).CanExecute && rig.Files.Writes == 0 && rig.Runner.Mutations == 0 && rig.Store.Saves == 0, "malformed status preview refuses " + item.Name);
            rig = new Rig(); var plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"); rig.Runner.StatusOutput = item.Output;
            Check(!(await rig.Service.ExecuteAsync(plan, true)).Success && rig.Files.Writes == 0 && rig.Runner.Mutations == 0 && rig.Store.Saves == 0, "malformed status execution refuses " + item.Name);
        }
        var single = new Rig(); single.Files.Data[ConfigPath] = Encoding.UTF8.GetBytes(Toml[..Toml.IndexOf("[[proxies]]\r\nname = 'beta'", StringComparison.Ordinal)]);
        single.Runner.Status = new() { ["alpha"] = "running" };
        var singlePlan = await single.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha");
        Check(singlePlan.CanExecute && (await single.Service.ExecuteAsync(singlePlan, true)).Success && single.Runner.Status.Count == 0, "disable final tunnel verifies official banner-only status");
        var recovery = await single.Service.PreviewRecoveryAsync(single.Store.Records.Values.Single());
        Check(recovery.CanExecute && (await single.Service.ExecuteRecoveryAsync(recovery, true)).Success && single.Runner.Status["alpha"] == "running", "recover final tunnel from empty status");
    }
    private static async Task PreCancelledCommand()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        // A unique nonexistent executable cannot launch even on the old implementation.
        // Cancellation must win over its launch error; no host command or system mutation runs.
        var missing = Path.Combine(AppContext.BaseDirectory, "missing-probe-" + Guid.NewGuid().ToString("N") + ".exe");
        var result = await new RemediationCommandRunner().RunAsync(new("cancelled-probe", missing, [], TimeSpan.FromSeconds(1)), cancellation.Token);
        Check(!result.Success && result.TimedOut && result.Output == "已取消", "already-cancelled command never attempts executable launch");
    }
    private static async Task OutputTruncation()
    {
        Check(new RemediationCommandResult(0, "OK").Success, "complete successful output accepted");
        Check(!new RemediationCommandResult(0, "OK", OutputTruncated: true).Success, "truncation overrides successful exit and intact prefix");
        Check(!new RemediationCommandResult(0, "OK", TimedOut: true).Success, "timeout overrides successful exit");
        Check(!new RemediationCommandResult(1, "OK").Success, "failure exit overrides intact output");
        var drain = typeof(RemediationCommandRunner).GetMethod("DrainAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("Production bounded reader unavailable");
        foreach (var length in new[] { 0, 65535, 65536, 65537, 131073 })
        {
            using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', length))));
            var result = await (Task<(string Output, bool Truncated)>)drain.Invoke(null, [reader, CancellationToken.None])!;
            Check(result.Output.Length == Math.Min(length, 65536) && result.Truncated == (length > 65536), "memory-only production bounded reader at " + length);
        }
        var evidence = new (string Operation, Func<Rig, Task<RemediationPlan>> Preview)[]
        {
            ("inspect-ip", rig => rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15))),
            ("inspect-service", rig => rig.Service.PreviewServiceAsync("VendorAgent", false)),
            ("inspect-frp", rig => rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")),
            ("frp-version", rig => rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha")),
            ("frp-status", rig => rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"))
        };
        foreach (var item in evidence)
        {
            var rig = new Rig(); rig.Runner.TruncateOperation = item.Operation;
            Check((await item.Preview(rig)).State == RemediationState.Unsupported && rig.Runner.Mutations == 0 && rig.Files.Writes == 0 && rig.Store.Saves == 0, "truncated preview evidence refused " + item.Operation);
            rig = new Rig(); var plan = await item.Preview(rig); rig.Runner.TruncateOperation = item.Operation;
            Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Unsupported && rig.Runner.Mutations == 0 && rig.Files.Writes == 0 && rig.Store.Saves == 0, "truncated execution evidence refused " + item.Operation);
        }
        foreach (var operation in new[] { "apply-ip", "apply-service", "frp-verify", "frp-reload" })
        {
            var rig = new Rig(); var plan = await PreviewForOperation(rig, operation); rig.Runner.TruncateOperation = operation;
            Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.RecoveryRequired
                && rig.Store.Records.Values.Single().CanRecover, "truncated apply never claimed successful " + operation);
            if (operation == "frp-verify") Check(!rig.Runner.Calls.Any(command => command.Operation == "frp-reload") && rig.Store.Backups.Count == 1, "truncated verify prevents reload and retains backup");
            rig.Runner.TruncateOperation = ""; var recovery = await rig.Service.PreviewRecoveryAsync(rig.Store.Records.Values.Single());
            Check(recovery.CanExecute && (await rig.Service.ExecuteRecoveryAsync(recovery, true)).Success, "truncated apply retains usable recovery " + operation);
        }
        foreach (var item in new[] { (Operation: "inspect-service", CompleteCalls: 2), (Operation: "frp-status", CompleteCalls: 3) })
        {
            var rig = new Rig(); var plan = await PreviewForOperation(rig, item.Operation); rig.Runner.TruncateOperation = item.Operation; rig.Runner.TruncateAfterCalls = item.CompleteCalls;
            Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.RecoveryRequired && rig.Runner.Mutations == 1 && rig.Store.Records.Values.Single().CanRecover, "truncated post-mutation evidence retains recovery " + item.Operation);
        }
        foreach (var operation in new[] { "recover-ip", "recover-service", "frp-verify", "frp-reload" })
        {
            var rig = new Rig(); var plan = await PreviewForOperation(rig, operation);
            Check((await rig.Service.ExecuteAsync(plan, true)).Success, "apply before recovery truncation " + operation);
            var recovery = await rig.Service.PreviewRecoveryAsync(rig.Store.Records.Values.Single()); rig.Runner.TruncateOperation = operation;
            Check((await rig.Service.ExecuteRecoveryAsync(recovery, true)).State == RemediationState.RecoveryRequired && rig.Store.Records.Values.Single().CanRecover, "truncated recovery not marked recovered " + operation);
        }
        foreach (var item in new[] { (Apply: "apply-ip", Inspect: "inspect-own-ip"), (Apply: "apply-service", Inspect: "inspect-service"), (Apply: "frp-reload", Inspect: "frp-status") })
        {
            var rig = new Rig(); await rig.Service.ExecuteAsync(await PreviewForOperation(rig, item.Apply), true);
            var record = rig.Store.Records.Values.Single(); var mutations = rig.Runner.Mutations; rig.Runner.TruncateOperation = item.Inspect;
            Check(!(await rig.Service.PreviewRecoveryAsync(record)).CanExecute && rig.Runner.Mutations == mutations && rig.Store.Records.Values.Single().State == RemediationState.Applied, "truncated recovery preview remains read-only " + item.Inspect);
        }
    }
    private static Task<RemediationPlan> PreviewForOperation(Rig rig, string operation) => operation.Contains("ip", StringComparison.Ordinal)
        ? rig.Service.PreviewIpBlockAsync("192.0.2.4", TimeSpan.FromMinutes(15)) : operation.Contains("service", StringComparison.Ordinal)
            ? rig.Service.PreviewServiceAsync("VendorAgent", false) : rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha");
    private static async Task FrpLifecycle()
    {
        var rig = new Rig(); var plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"); var result = await rig.Service.ExecuteAsync(plan, true);
        Check(result.State == RemediationState.Applied && rig.Files.Writes == 1 && rig.Runner.Mutations == 1, "one config write and reload");
        Check(rig.Runner.Status.Count == 1 && rig.Runner.Status["beta"] == "running", "other target unaffected");
        var record = rig.Store.Records.Values.Single(); Check(rig.Store.Backups[record.Id].SequenceEqual(Encoding.UTF8.GetBytes(Toml)), "original retained before changes");
        var recovery = await rig.Service.PreviewRecoveryAsync(record); Check(recovery.CanExecute && rig.Files.Writes == 1 && rig.Runner.Mutations == 1, "restore preview no write");
        Check((await rig.Service.ExecuteRecoveryAsync(recovery, true)).State == RemediationState.Recovered && rig.Files.Data[ConfigPath].SequenceEqual(Encoding.UTF8.GetBytes(Toml)), "restore original exact bytes");
        Check(rig.Runner.Status.Count == 2 && rig.Runner.Status["beta"] == "running", "other tunnel remains unchanged");
        Check(rig.Runner.Calls.All(c => c.FileName == RemediationSafety.PowerShellPath || c.FileName == FrpcPath), "exact binary only");
        Check(rig.Runner.Calls.Where(c => c.Operation == "frp-reload").All(c => c.Arguments.SequenceEqual(new[] { "reload", "-c", ConfigPath })), "fixed CLI argument list");
        rig = new Rig(); plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha");
        rig.Runner.StatusSequence = attempt => attempt < 3 ? "partial status" : rig.Runner.FakeStatusForProbe();
        var transitioned = await rig.Service.ExecuteAsync(plan, true);
        Check(transitioned.State == RemediationState.Applied && rig.Runner.StatusReads == 3,
            "transient incomplete reload status retries before a confirmed steady state");
        rig = new Rig(); plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha");
        rig.Runner.StatusSequence = _ => "persistently incomplete status";
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.RecoveryRequired && rig.Runner.StatusReads == 8
            && rig.Store.Backups.Count == 1, "eighth invalid status fails closed and retains encrypted recovery authority");
        Check(Enum.GetValues<RemediationKind>().All(kind => kind.ToDisplayText() != kind.ToString())
            && Enum.GetValues<RemediationState>().All(state => state.ToDisplayText() != state.ToString()), "all remediation display enums have Chinese labels");
    }
    private static async Task FrpConflicts()
    {
        var rig = new Rig(); var plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"); rig.Files.Data[ConfigPath] = Encoding.UTF8.GetBytes(Toml + "# external\n");
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Conflict && rig.Files.Writes == 0 && rig.Runner.Mutations == 0, "preview hash changed");
        rig = new Rig(); plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"); rig.Runner.Frp.StartTicks++;
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.Conflict && rig.Files.Writes == 0, "birth changed");
        rig = new Rig(); plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"); rig.Runner.FailOperation = "frp-reload";
        Check((await rig.Service.ExecuteAsync(plan, true)).State == RemediationState.RecoveryRequired && rig.Files.Writes == 1 && rig.Store.Backups.Count == 1, "partial config change retains record");
        rig.Runner.FailOperation = ""; var record = rig.Store.Records.Values.Single(); var recovery = await rig.Service.PreviewRecoveryAsync(record);
        Check(recovery.CanExecute && (await rig.Service.ExecuteRecoveryAsync(recovery, true)).Success, "recover interrupted frp apply");
        rig = new Rig(); plan = await rig.Service.PreviewFrpAsync(ConfigPath, 4242, "alpha"); await rig.Service.ExecuteAsync(plan, true); record = rig.Store.Records.Values.Single();
        rig.Files.Data[ConfigPath] = Encoding.UTF8.GetBytes(Toml + "# external\n"); var writes = rig.Files.Writes;
        Check((await rig.Service.PreviewRecoveryAsync(record)).State == RemediationState.Conflict && rig.Files.Writes == writes, "external change never overwritten");
    }

    private static Task InvokeViewModel(WinKit.ViewModels.SecurityActionsViewModel vm, string method, params object?[] arguments)
        => (Task)(typeof(WinKit.ViewModels.SecurityActionsViewModel).GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Viewmodel method unavailable: " + method)).Invoke(vm, arguments)!;
    private static async Task WaitForIdleAsync(WinKit.ViewModels.SecurityActionsViewModel vm)
    {
        if (!vm.IsBusy) return;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        System.ComponentModel.PropertyChangedEventHandler handler = (_, _) => { if (!vm.IsBusy) idle.TrySetResult(); };
        vm.PropertyChanged += handler;
        try { if (!vm.IsBusy) idle.TrySetResult(); await idle.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { vm.PropertyChanged -= handler; }
    }
    private static async Task ViewModelBusy()
    {
        foreach (var kind in new[] { "ip", "stop", "restart", "frp" })
        {
            var rig = new Rig(); var busy = new List<bool>();
            using var vm = new WinKit.ViewModels.SecurityActionsViewModel(_ => { }, busy.Add, rig.Service)
            {
                SourceIp = "192.0.2.4", ServiceName = "VendorAgent", FrpConfigPath = ConfigPath, FrpProcessId = "4242", TunnelName = "alpha"
            };
            Check(busy.Count == 0 && rig.Runner.Calls.Count == 0, "constructor and recovery list only read memory " + kind);
            await WaitForIdleAsync(vm); vm.Refresh(); await WaitForIdleAsync(vm);
            Check(busy.Count == 0 && rig.Runner.Calls.Count == 0, "refresh does not occupy global writer " + kind);
            rig.Runner.PauseOperation = kind == "ip" ? "inspect-ip" : kind == "frp" ? "inspect-frp" : "inspect-service";
            rig.Runner.ContinueOperation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var preview = kind == "ip" ? InvokeViewModel(vm, "PreviewIpAsync") : kind == "frp" ? InvokeViewModel(vm, "PreviewFrpAsync") : InvokeViewModel(vm, "PreviewServiceAsync", kind == "restart");
            Check(vm.IsBusy && !vm.InputsEnabled && !vm.ExecuteCommand.CanExecute(null) && !vm.PreviewIpCommand.CanExecute(null)
                && busy.Count == 0 && rig.Runner.Mutations == 0, "pending actual preview only blocks local inputs " + kind);
            var calls = rig.Runner.Calls.Count; vm.Refresh(); vm.PreviewStopServiceCommand.Execute(null);
            Check(rig.Runner.Calls.Count == calls && busy.Count == 0, "local preview avoids duplicate reads without global writer " + kind);
            rig.Runner.ContinueOperation.SetResult(); await preview;
            Check(!vm.IsBusy && vm.InputsEnabled && vm.ExecuteCommand.CanExecute(null) && busy.Count == 0 && rig.Store.Saves == 0, "completed preview remains read-only " + kind);
            System.Windows.MessageBox.Result = System.Windows.MessageBoxResult.Cancel;
            await InvokeViewModel(vm, "ExecuteAsync");
            Check(busy.Count == 0 && rig.Runner.Mutations == 0 && System.Windows.MessageBox.DefaultResult == System.Windows.MessageBoxResult.Cancel, "cancelled confirmation does not occupy writer or mutate " + kind);
            System.Windows.MessageBox.Result = System.Windows.MessageBoxResult.OK;
            await InvokeViewModel(vm, "ExecuteAsync");
            Check(busy.SequenceEqual(new[] { true, false }) && !vm.IsBusy && rig.Runner.Mutations == 1 && vm.Recoveries.Count == 1, "confirmed actual action balances global writer " + kind);
            vm.SelectedRecovery = vm.Recoveries.Single();
            rig.Runner.PauseOperation = kind == "ip" ? "inspect-own-ip" : kind == "frp" ? "inspect-frp" : "inspect-service";
            rig.Runner.ContinueOperation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var recovery = InvokeViewModel(vm, "PreviewRecoveryAsync");
            Check(vm.IsBusy && busy.Count == 2 && rig.Runner.Mutations == 1, "pending recovery preview does not occupy writer " + kind);
            rig.Runner.ContinueOperation.SetResult(); await recovery;
            Check(!vm.IsBusy && vm.ExecuteCommand.CanExecute(null) && busy.Count == 2, "completed recovery preview remains read-only " + kind);
            await InvokeViewModel(vm, "ExecuteAsync");
            Check(busy.SequenceEqual(new[] { true, false, true, false }) && !vm.IsBusy && rig.Runner.Mutations == 2
                && rig.Store.Records.Values.Single().State == RemediationState.Recovered, "confirmed recovery balances global writer " + kind);
        }
        var cancellationRig = new Rig(); var cancellationBusy = new List<bool>();
        using (var vm = new WinKit.ViewModels.SecurityActionsViewModel(_ => { }, cancellationBusy.Add, cancellationRig.Service) { SourceIp = "192.0.2.4" })
        {
            await WaitForIdleAsync(vm);
            cancellationRig.Runner.PauseOperation = "inspect-ip"; cancellationRig.Runner.ContinueOperation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var preview = InvokeViewModel(vm, "PreviewIpAsync"); Check(vm.IsBusy, "pending preview before disposal");
            vm.Dispose(); await preview;
            Check(!vm.IsBusy && cancellationBusy.Count == 0 && cancellationRig.Runner.Mutations == 0, "cancelled read releases local busy without writer");
        }
        var failingRig = new Rig(); var failingBusy = new List<bool>();
        using (var vm = new WinKit.ViewModels.SecurityActionsViewModel(_ => throw new IOException("fake status callback failure"), failingBusy.Add, failingRig.Service) { SourceIp = "192.0.2.4" })
        {
            await WaitForIdleAsync(vm); await InvokeViewModel(vm, "PreviewIpAsync"); await InvokeViewModel(vm, "ExecuteAsync");
            Check(!vm.IsBusy && failingBusy.SequenceEqual(new[] { true, false }) && failingRig.Runner.Mutations == 1, "exception after apply releases global writer");
        }
        var slowRig = new Rig(); var slowBusy = new List<bool>();
        using (var vm = new WinKit.ViewModels.SecurityActionsViewModel(_ => { }, slowBusy.Add, slowRig.Service))
        {
            await WaitForIdleAsync(vm);
            vm.Recoveries.Add(new RemediationRecoveryRecord { Id = "last-success" });
            using var gate = new ManualResetEventSlim(false); slowRig.Store.ReadGate = gate;
            var before = slowRig.Store.LoadCalls; var previousFeedback = vm.ResultText; var timer = System.Diagnostics.Stopwatch.StartNew(); vm.Refresh();
            Check(timer.ElapsedMilliseconds < 500 && vm.IsBusy && slowBusy.Count == 0, "slow storage never blocks dispatcher or global navigation");
            await WaitForIdleAsync(vm);
            Check(vm.RecoveryReadSummary.Contains("超时") && vm.ResultText == previousFeedback && vm.Recoveries.Single().Id == "last-success", "timeout uses separate feedback and retains last recovery list");
            vm.Refresh(); gate.Set(); await WaitForIdleAsync(vm);
            Check(slowRig.Store.LoadCalls == before + 1 && slowBusy.Count == 0 && vm.Recoveries.Count == 0, "refresh reuses one quarantined read and applies success");
        }
        System.Windows.MessageBox.Result = System.Windows.MessageBoxResult.Cancel;
    }
    private sealed class Rig
    {
        public bool Admin = true; public DateTimeOffset Now = Epoch;
        public readonly MemoryStore Store = new(); public readonly MemoryFiles Files = new(); public readonly FakeRunner Runner;
        public readonly RemediationService Service;
        public Rig() { Files.Data[ConfigPath] = Encoding.UTF8.GetBytes(Toml); Files.Data[FrpcPath] = Binary; Runner = new(Files, Store); Service = new(Runner, Store, Files, () => Admin, () => Now); }
    }
    private sealed class MemoryStore : IRemediationRecoveryStore
    {
        public readonly Dictionary<string, RemediationRecoveryRecord> Records = []; public readonly Dictionary<string, byte[]> Backups = [];
        public int Saves; public bool FailSave; public int LoadCalls; public ManualResetEventSlim? ReadGate;
        public IReadOnlyList<RemediationRecoveryRecord> Load() { Interlocked.Increment(ref LoadCalls); ReadGate?.Wait(TimeSpan.FromSeconds(20)); return Records.Values.Select(Clone).ToArray(); }
        public void Save(RemediationRecoveryRecord record, byte[]? originalConfig = null) { if (FailSave) throw new IOException("fake store unavailable"); Saves++; if (originalConfig is not null) Backups.Add(record.Id, originalConfig.ToArray()); Records[record.Id] = Clone(record); }
        public byte[] ReadOriginalConfig(string id) => Backups[id].ToArray();
        private static RemediationRecoveryRecord Clone(RemediationRecoveryRecord record) => JsonSerializer.Deserialize<RemediationRecoveryRecord>(JsonSerializer.Serialize(record))!;
    }
    private sealed class MemoryFiles : IRemediationFileAccess
    {
        public readonly Dictionary<string, byte[]> Data = new(StringComparer.OrdinalIgnoreCase); public int Writes;
        public byte[] Read(string path, int maxBytes = 2 * 1024 * 1024) => Data[path].ToArray();
        public void WriteIfHash(string path, string expectedHash, byte[] content) { if (RemediationSafety.Sha256(Data[path]) != expectedHash) throw new InvalidDataException("fake conflict"); Writes++; Data[path] = content.ToArray(); }
    }
    private sealed class FakeRunner(MemoryFiles files, MemoryStore store) : IRemediationCommandRunner
    {
        public readonly List<RemediationCommand> Calls = [];
        public Func<int, string>? StatusSequence;
        public int StatusReads;
        public RemediationIpContext Ip = new() { LocalAddresses = ["10.0.0.2"], FirewallEnabled = true };
        public RemediationServiceIdentity Svc = new() { Name = "VendorAgent", State = "Running", PathName = @"C:\Vendor\agent.exe", Executable = @"C:\Vendor\agent.exe", ProcessExecutable = @"C:\Vendor\agent.exe", ServicesOnProcess = 1, LaunchProtected = 0, StartName = "LocalSystem", ServiceType = "Own Process", StartMode = "Auto", BinaryHash = new string('A', 64), ProcessId = 100, StartTicks = 999, AcceptStop = true };
        public RemediationFrpIdentity Frp = new() { ProcessId = 4242, StartTicks = 123456, ExecutablePath = FrpcPath, CommandLine = '"' + FrpcPath + "\" -c \"" + ConfigPath + '"', BinaryHash = RemediationSafety.Sha256(Binary), ListenerOwner = 4242, ListenerAddress = "127.0.0.1", MatchingInstances = 1 };
        public Dictionary<string, string> Status = new(StringComparer.Ordinal) { ["alpha"] = "running", ["beta"] = "running" };
        public int Mutations; public string Version = "0.61.1", FailOperation = "", TruncateOperation = "";
        public string? StatusOutput; public int TruncateAfterCalls;
        public string PauseOperation = ""; public TaskCompletionSource? ContinueOperation;
        public string FakeStatusForProbe() => FakeStatus();
        private string FakeStatus()
        {
            var text = new StringBuilder(); text.AppendLine("Proxy Status..."); text.AppendLine();
            foreach (var group in Status.GroupBy(pair => pair.Key == "beta" ? "UDP" : "TCP"))
            {
                text.Append(StatusTable(group.Key, group.Select(pair => new[] { pair.Key, pair.Value, "127.0.0.1:1", "", ":2", "" }).ToArray()));
            }
            return text.ToString();
        }
        public async Task<RemediationCommandResult> RunAsync(RemediationCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Calls.Add(command);
            if (command.Operation == PauseOperation && ContinueOperation is not null) await ContinueOperation.Task.WaitAsync(cancellationToken);
            if (command.FileName == RemediationSafety.PowerShellPath)
            {
                Check(command.Arguments.Count == 5 && command.Arguments[3] == "-EncodedCommand", "encoded fixed PowerShell only");
                var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[4]));
                Scripts[command.Operation] = script;
                if (command.Operation is "apply-service" or "recover-service")
                    Scripts[command.Operation + "-" + (command.Operation == "apply-service" ? store.Records.Values.Last().ExpectedServiceState : Svc.State)] = script;
            }
            var mutation = command.Operation is "apply-ip" or "recover-ip" or "apply-service" or "recover-service" or "frp-reload";
            if (mutation) { Check(store.Records.Values.Any(r => r.State == RemediationState.RecoveryRequired), "evidence durable before mutation"); Mutations++; }
            if (command.Operation == FailOperation) return new RemediationCommandResult(1, "fake failure");
            var output = command.Operation switch
            {
                "inspect-ip" => JsonSerializer.Serialize(Ip), "inspect-service" => JsonSerializer.Serialize(Svc), "inspect-frp" => JsonSerializer.Serialize(Frp),
                "frp-version" => Version, "frp-status" => StatusSequence is null || Mutations == 0 ? StatusOutput ?? FakeStatus() : StatusSequence(++StatusReads),
                "frp-verify" => "syntax is ok", "frp-reload" => "reload success", "apply-ip" or "recover-ip" or "inspect-own-ip" or "apply-service" or "recover-service" => "OK",
                _ => throw new InvalidOperationException("Unrecognized fake operation: " + command.Operation)
            };
            if (command.Operation is "apply-service" or "recover-service")
            {
                Svc.State = command.Operation == "recover-service" ? "Running" : store.Records.Values.Last().ExpectedServiceState;
                Svc.ProcessId = Svc.State == "Stopped" ? 0 : 101; Svc.StartTicks = Svc.State == "Stopped" ? 0 : 1000;
                Svc.ProcessExecutable = Svc.State == "Stopped" ? "" : Svc.Executable; Svc.ServicesOnProcess = Svc.State == "Stopped" ? 0 : 1;
            }
            if (command.Operation == "frp-reload") { if (Encoding.UTF8.GetString(files.Data[ConfigPath]).Contains("name = 'alpha'", StringComparison.Ordinal)) Status["alpha"] = "running"; else Status.Remove("alpha"); }
            return new RemediationCommandResult(0, output, OutputTruncated: command.Operation == TruncateOperation && Calls.Count(call => call.Operation == command.Operation) > TruncateAfterCalls);
        }
    }
}
