using System.Diagnostics;
using System.Text.Json;
using WinKit.Services;

// Fixture/delegate only: never invokes the production collectors, host queries, or remediation.
var passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    passed++;
}
async Task ExpectCancellation(Func<Task> action, string description)
{
    try { await action(); throw new InvalidOperationException("FAIL: " + description); }
    catch (OperationCanceledException) { passed++; }
}

const string socketRows = """
Active Connections
  Proto Local Address Foreign Address State PID
  TCP 0.0.0.0:3389 0.0.0.0:0 LISTENING 12
  TCP 10.0.0.4:3389 198.51.100.1:51000 ESTABLISHED 12
  TCP 10.0.0.4:3389 203.0.113.9:52000 ESTABLISHED 12
  TCP [fe80::1%2]:55000 [2001:db8::2]:443 ESTABLISHED 13
  UDP [::]:5353 *:* 14
  TCP bad:port 203.0.113.9:443 ESTABLISHED nope
""";
var sockets = NetworkConnectionParser.Parse(socketRows);
Check(sockets.Items.Count == 5, "all valid numeric socket rows retained");
Check(sockets.Items.Count(item => item.LocalPort == 3389) == 3, "shared local port does not collapse remotes");
Check(sockets.Items[1].RemoteAddress == "198.51.100.1" && sockets.Items[2].RemotePort == 52000, "independent remote endpoints preserved");
Check(sockets.Items[0].Direction == "Listener" && sockets.Items[0].RemotePort is null, "TCP listen evidence is explicit");
Check(NetworkConnectionParser.Parse("TCP [::]:3389 [::]:0 正在侦听 12").Items.Single().Direction == "Listener", "unspecified remote endpoint recognizes localized listener state");
Check(sockets.Items.Skip(1).All(item => item.Direction == "Unknown"), "session/UDP direction never inferred from port numbers");
Check(sockets.Items[3].RemoteEndpoint == "[2001:db8::2]:443", "IPv6 endpoint retained with display brackets");
Check(sockets.Items[4].RemotePort is null && sockets.Items[4].State == "Bound", "UDP binding does not invent remote endpoint");
Check(sockets.Notes.Count == 1, "malformed socket input is visible as coverage note");
Check(NetworkConnectionParser.Parse(socketRows, 1).Items.Count == 1 && NetworkConnectionParser.Parse(socketRows, 1).Notes.Count > 0, "socket row limit surfaced");
Check(NetworkConnectionParser.Parse(new string('x', 4 * 1024 * 1024 + 1)).Items.Count == 0, "socket input size bounded");

const string rcm = "Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational";
const string lsm = "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational";
static string Event(int id, string body, string time = "2026-01-02T03:04:05.0000000Z") =>
    $"<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Fixture'/><EventID>{id}</EventID><TimeCreated SystemTime='{time}'/><EventRecordID>123</EventRecordID></System>{body}</Event>";
var securityXml = Event(4624, "<EventData><Data Name='IpAddress'>198.51.100.8</Data><Data Name='SubjectUserName'>actor</Data><Data Name='LogonType'>10</Data><Data Name='TargetDomainName'>LAB</Data><Data Name='TargetUserName'>alice</Data><Data Name='Password'>secret-marker</Data><Data>position-is-not-a-field</Data></EventData>");
var security = LoginEventParser.Parse("Security", securityXml).Items.Single();
Check(security.Account == @"LAB\alice" && security.SourceAddress == "198.51.100.8", "security maps named target account and source irrespective of order");
Check(security.LogonType.StartsWith("10", StringComparison.Ordinal) && security.EventId == 4624 && security.RecordId == 123, "security logon identity and type retained");
Check(!JsonSerializer.Serialize(security).Contains("secret-marker", StringComparison.Ordinal) && !security.Fields.ContainsKey("Password"), "unallowlisted sensitive event fields omitted");
var failure = LoginEventParser.Parse("Security", Event(4625, "<EventData><Data Name='IpAddress'>-</Data><Data Name='SubjectUserName'>actor</Data><Data Name='Status'>0xC000006D</Data></EventData>")).Items.Single();
Check(failure.SourceAddress.Length == 0 && failure.Account.Length == 0 && failure.Outcome.Contains("失败", StringComparison.Ordinal), "missing target/source stay unknown rather than reusing actor");
var authentication = LoginEventParser.Parse(rcm, Event(1149, "<UserData><EventXML xmlns='urn:fixture'><Param3>203.0.113.5</Param3><Param1>bob</Param1><Param2>LAB</Param2></EventXML></UserData>")).Items.Single();
Check(authentication.Account == @"LAB\bob" && authentication.SourceAddress == "203.0.113.5", "RDP1149 schema-named Param nodes mapped without positional indexing");
Check(authentication.Outcome.Contains("不代表会话已建立", StringComparison.Ordinal), "RDP authentication does not assert established session");
var session = LoginEventParser.Parse(lsm, Event(21, "<UserData><EventXML xmlns='urn:fixture'><Address>192.0.2.4</Address><SessionID>7</SessionID><User>LAB\\carol</User></EventXML></UserData>")).Items.Single();
Check(session.SourceAddress == "192.0.2.4" && session.Fields["SessionID"] == "7", "RDP named session userdata retained");
Check(LoginEventParser.Parse("Unknown", securityXml).Items.Count == 0, "unknown login channel rejected");
Check(LoginEventParser.Parse("Security", Event(9999, "")).Items.Count == 0, "unrelated security IDs excluded");
Check(LoginEventParser.Parse("Security", Event(4624, "", "not-time")).Issues.Count > 0, "malformed login time visible");
Check(LoginEventParser.Parse("Security", "<!DOCTYPE Event [<!ENTITY x SYSTEM 'file:///never-read'>]><Event>&x;</Event>").Items.Count == 0, "含 DOCTYPE 的输入被拒绝");
Check(LoginEventParser.Parse("Security", securityXml + securityXml, 1).Items.Count == 1 && LoginEventParser.Parse("Security", securityXml + securityXml, 1).Notes.Count > 0, "login count limit visible as coverage note");
Check(LoginEventParser.Parse("Security", new string('x', 4 * 1024 * 1024 + 1)).Issues.Count > 0, "login input size bounded");

const string ini = """
[common]
server_addr = broker.invalid
token = secret-marker
[rdp]
type = tcp
local_ip = 127.0.0.1
local_port = 3389
remote_port = 63389
[web]
type = http
local_port = 8080
""";
var iniResult = FrpConfigParser.Parse(@"C:\frp\frpc.ini", ini);
Check(iniResult.Entries.Count == 2 && iniResult.Entries[0].RemotePort == 63389, "explicit simple INI proxy mappings parsed");
Check(iniResult.Entries[1].LocalAddress == "" && iniResult.Entries[1].RemotePort is null, "absent frpc address/entry port remain unknown");
Check(!JsonSerializer.Serialize(iniResult).Contains("secret-marker", StringComparison.Ordinal), "frpc credentials and raw config not retained");
const string toml = """
serverAddr = "broker.invalid"
auth.token = "secret-marker"
[[proxies]]
name = "rdp"
type = "tcp"
localIP = '127.0.0.1'
localPort = 3389
remotePort = 63389 # comment
[[proxies]]
name = "web"
type = "http"
localPort = 8080
""";
var tomlResult = FrpConfigParser.Parse(@"C:\frp\frpc.toml", toml);
Check(tomlResult.Entries.Count == 2 && tomlResult.Entries[0].LocalPort == 3389, "strict scalar TOML mapping parsed");
Check(!JsonSerializer.Serialize(tomlResult).Contains("secret-marker", StringComparison.Ordinal), "TOML authentication field never emitted");
Check(FrpConfigParser.Parse("x.toml", toml.Replace("localPort = 3389", "localPort = \"3389\"", StringComparison.Ordinal)).Entries.Count == 1, "quoted TOML port not coerced into number");
Check(FrpConfigParser.Parse("x.toml", toml.Replace("type = \"tcp\"", "type = tcp", StringComparison.Ordinal)).Entries.Count == 1, "unquoted TOML string not accepted");
Check(FrpConfigParser.Parse("x.ini", "[a]\ntype=tcp\nlocal_port=3389\nlocal_port=3390").Entries.Count == 0, "duplicate INI mapping field rejects candidate");
Check(FrpConfigParser.Parse("x.toml", "[[proxies]]\nname='a'\ntype='tcp'\nlocalPort=3389\nlocalPort=3390").Entries.Count == 0, "duplicate TOML mapping field rejects candidate");
Check(FrpConfigParser.Parse("x.ini", "[a]\ntype=tcp\nlocal_port=3389\n[a]\ntype=tcp\nlocal_port=3390").Entries.Count == 0, "duplicate names do not confirm ambiguous mappings");
Check(FrpConfigParser.Parse("x.toml", "includes=['more.toml']\n" + toml).Entries.Count == 0, "includes do not produce inferred active mappings");
Check(FrpConfigParser.Parse("x.ini", "[common]\nstart=web\n" + ini).Entries.Count == 0, "start selector is not ignored");
Check(FrpConfigParser.Parse("x.ini", ini + "\n# {{ env }}").Entries.Count == 0, "template is not evaluated or guessed");
Check(FrpConfigParser.Parse("x.ini", "[a]\ntype=tcp\nlocal_port=3389\nplugin=http_proxy").Entries.Count == 0, "INI plugin does not masquerade as local-port proxy");
Check(FrpConfigParser.Parse("x.toml", "[[proxies]]\nname='a'\ntype='tcp'\nlocalPort=3389\n[proxies.plugin]\ntype='http_proxy'").Entries.Count == 0, "nested TOML proxy table is conservatively excluded");
Check(FrpConfigParser.Parse("x.toml", "[[proxies]]\nname='a'\ntype='tcp'\nlocalPort=3389\n[ proxies . plugin ]\ntype='http_proxy'").Entries.Count == 0, "whitespace in a nested proxy header cannot publish partial evidence");
Check(FrpConfigParser.Parse("x.toml", "[[proxies]]\nname='a'\ntype='tcp'\nlocalPort=3389\n[[visitors]]\nname='visitor'").Entries.Count == 1, "unrelated table commits preceding proxy");
const string delayedPlugin = "[[proxies]]\nname='a'\ntype='tcp'\nlocalPort=3389\n[log]\nlevel='info'\n[proxies.plugin]\ntype='http_proxy'";
var delayedPluginResult = FrpConfigParser.Parse("x.toml", delayedPlugin);
Check(delayedPluginResult.Entries.Count == 0 && delayedPluginResult.Issues.Count > 0, "nested proxy header after an unrelated table still excludes the same proxy with a reason");
var delayedThenNext = FrpConfigParser.Parse("x.toml", delayedPlugin + "\n[[proxies]]\nname='b'\ntype='udp'\nlocalPort=5353");
Check(delayedThenNext.Entries.Count == 1 && delayedThenNext.Entries[0].Name == "b", "unsupported earlier proxy does not invalidate the next independent proxy");
var previousThenPlugin = FrpConfigParser.Parse("x.toml", "[[proxies]]\nname='previous'\ntype='tcp'\nlocalPort=22\n" + delayedPlugin.Replace("[proxies.plugin]", "[ \"proxies\" . plugin ]"));
Check(previousThenPlugin.Entries.Count == 1 && previousThenPlugin.Entries[0].Name == "previous" && previousThenPlugin.Issues.Count > 0, "quoted nested headers invalidate only the nearest array item after an unrelated table");
const string inlineToml = "proxies = [{ name='a', type='tcp', localPort=3389, note='comma, # stays quoted' }, {name='b', type='udp', localPort=5353}]";
Check(FrpConfigParser.Parse("x.toml", inlineToml).Entries.Count == 2, "flat inline proxy arrays accept whitespace and quoted commas");
foreach (var invalidInline in new[] { inlineToml.Replace("localPort=3389", "localPort='3389'"), inlineToml.Replace("name='a'", "name='a', name='dup'"), inlineToml.Replace("localPort=3389", "localPort=3389, plugin={type='http_proxy'}"), inlineToml + " garbage" })
{
    var result = FrpConfigParser.Parse("x.toml", invalidInline);
    Check(result.Entries.Count == 0 && result.Issues.Count > 0, "ambiguous inline array is rejected with a reason");
}
Check(FrpConfigParser.Parse("x.ini", "[a]\ntype=tcp\nlocal_port=0").Entries.Count == 0, "invalid local port rejected");
Check(FrpConfigParser.Parse("x.ini", "[a]\ntype=tcp\nlocal_port=3389\nenabled=maybe").Entries.Count == 0, "ambiguous enabled value rejected");
Check(FrpConfigParser.Parse("x.ini", ini, 1).Entries.Count == 1 && FrpConfigParser.Parse("x.ini", ini, 1).Issues.Count > 0, "frpc mapping cap visible");
Check(FrpConfigParser.Parse("x.json", ini).Entries.Count == 0 && FrpConfigParser.Parse("x.ini", new string('x', 256 * 1024 + 1)).Entries.Count == 0, "unsupported config formats and large inputs excluded");

Check(FrpConfigParser.Parse("x.ini", ini + new string('\n', 16_384)).Entries.Count == 0, "oversized INI line count never returns a partial mapping");
Check(FrpConfigParser.Parse("x.toml", toml + new string('\n', 16_384)).Entries.Count == 0, "oversized TOML line count never returns a partial mapping");

const string frpc = @"C:\Program Files\frp\frpc.exe";
Check(FrpProcessEvidence.TryGetExplicitConfigPath("\"" + frpc + "\" -c \"C:\\frp config\\frpc.toml\"", frpc, out var config) && config == @"C:\frp config\frpc.toml", "quoted explicit local frpc config path accepted");
Check(FrpProcessEvidence.TryGetExplicitConfigPath("frpc.exe --config=C:\\frp\\frpc.ini", frpc, out _), "unambiguous equals config option accepted");
foreach (var command in new[] { "frpc.exe", "frpc.exe -c relative.ini", "frpc.exe -c C:\\frp\\frpc.ini --config C:\\other.ini", "frpc.exe reload -c C:\\frp\\frpc.ini", "frpc.exe -c \\\\host\\share\\frpc.ini", "frpc.exe -c C:\\%USER%\\frpc.ini", "frpc.exe -c C:\\frp\\frpc.ini:secret", "frpc.exe -c \"C:\\frp\\frpc.ini", "frpc.exe -c C:\\frp\\frpc.json" })
    Check(!FrpProcessEvidence.TryGetExplicitConfigPath(command, frpc, out _), "unsupported/ambiguous/remote config invocation rejected");
Check(!FrpProcessEvidence.TryGetExplicitConfigPath("C:\\other\\frpc.exe -c C:\\frp\\frpc.ini", frpc, out _), "absolute command executable must match sampled executable");

var networkItem = sockets.Items[1];
var tunnel = new FrpTunnelItem { Name = "fixture", ProcessId = 8, ConfirmedProcessConfig = true };
Task<NetworkConnectionParseResult> Network(CancellationToken _) => Task.FromResult(new NetworkConnectionParseResult([networkItem], ["fixture network issue"]));
Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues)> Logins(CancellationToken _) => Task.FromResult<(IReadOnlyList<LoginEventItem>, IReadOnlyList<string>)>(([security], []));
Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues)> Frp(CancellationToken _) => Task.FromResult<(IReadOnlyList<FrpTunnelItem>, IReadOnlyList<string>)>(([tunnel], []));
var snapshot = await new ExposureSnapshotService(Network, Logins, Frp, TimeSpan.FromSeconds(1)).CaptureAsync();
Check(snapshot.Connections.Single() == networkItem && snapshot.LoginEvents.Single() == security && snapshot.Tunnels.Single() == tunnel, "snapshot keeps successful source records");
Check(snapshot.Issues.Contains("fixture network issue") && (DateTimeOffset.UtcNow - snapshot.CollectedAt).Duration() < TimeSpan.FromSeconds(2), "snapshot timestamp and source issues retained");
Check(snapshot.StateFor(ExposureSources.Network).IsStale && !snapshot.StateFor(ExposureSources.Network).LastSuccessfulAt.HasValue && !snapshot.StateFor(ExposureSources.Logins).IsStale, "returned network issues mean incomplete while peers remain fresh");
var partial = await new ExposureSnapshotService(_ => throw new UnauthorizedAccessException("secret-marker"), Logins, Frp, TimeSpan.FromSeconds(1)).CaptureAsync();
Check(partial.Connections.Count == 0 && partial.LoginEvents.Count == 1 && partial.Tunnels.Count == 1 && partial.Issues.Count > 0, "one failed collector does not discard peer sources");
Check(!string.Join("", partial.Issues).Contains("secret-marker", StringComparison.Ordinal), "exception content not leaked into telemetry issues");
var fixtureTime = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
var phase = 0;
var updatedTunnel = new FrpTunnelItem { Name = "new-peer", ProcessId = 9, ConfirmedProcessConfig = true };
var retainedService = new ExposureSnapshotService(
    _ => Task.FromResult(new NetworkConnectionParseResult(phase == 0 ? [networkItem] : [], phase == 1 ? ["network output incomplete"] : [])),
    _ => Task.FromResult<(IReadOnlyList<LoginEventItem>, IReadOnlyList<string>)>((phase == 0 ? [security] : [], phase == 1 ? ["Security denied; RDP still readable"] : [])),
    _ => Task.FromResult<(IReadOnlyList<FrpTunnelItem>, IReadOnlyList<string>)>((phase == 0 ? [tunnel] : phase == 1 ? [updatedTunnel] : [], phase == 2 ? ["frpc identity/config ambiguous"] : [])),
    TimeSpan.FromSeconds(1), () => fixtureTime);
var firstGood = await retainedService.CaptureAsync();
Check(ExposureSources.All.All(s => !firstGood.StateFor(s).IsStale && firstGood.StateFor(s).LastSuccessfulAt == fixtureTime), "each source establishes independent last success");
phase = 1; fixtureTime = fixtureTime.AddSeconds(30);
var retained = await retainedService.CaptureAsync();
Check(retained.Connections.Single() == networkItem && retained.LoginEvents.Single() == security, "internal issue results retain prior network and denied login evidence");
Check(retained.Tunnels.Single() == updatedTunnel && !retained.StateFor(ExposureSources.Frp).IsStale, "successful peer replaces its own rows during partial failure");
Check(retained.StateFor(ExposureSources.Network).IsStale && retained.StateFor(ExposureSources.Network).LastSuccessfulAt == firstGood.CollectedAt && retained.StateFor(ExposureSources.Logins).IsStale, "partial source never advances last complete success");
Check(retained.Issues.Any(i => i.Contains("不能据此确认异常已解除", StringComparison.Ordinal)) && retained.StateFor(ExposureSources.Logins).Issues.Contains("Security denied; RDP still readable"), "incomplete coverage and channel reason remain explicit");
phase = 2; fixtureTime = fixtureTime.AddSeconds(30);
var peerFailure = await retainedService.CaptureAsync();
Check(peerFailure.Connections.Count == 0 && peerFailure.LoginEvents.Count == 0 && !peerFailure.StateFor(ExposureSources.Network).IsStale && !peerFailure.StateFor(ExposureSources.Logins).IsStale, "complete empty recovery replaces stale rows independently");
Check(peerFailure.Tunnels.Single() == updatedTunnel && peerFailure.StateFor(ExposureSources.Frp).IsStale && peerFailure.StateFor(ExposureSources.Frp).LastSuccessfulAt == retained.CollectedAt, "frp returned issues retain its last successful mapping");
phase = 3; fixtureTime = fixtureTime.AddSeconds(30);
var recovered = await retainedService.CaptureAsync();
Check(recovered.Connections.Count == 0 && recovered.LoginEvents.Count == 0 && recovered.Tunnels.Count == 0 && recovered.Issues.Count == 0, "all complete-empty recovery clears stale evidence and issues");
Check(ExposureSources.All.All(s => !recovered.StateFor(s).IsStale && recovered.StateFor(s).LastSuccessfulAt == fixtureTime), "recovery advances each source last success");
var legacyUnknown = new ExposureSnapshot { CollectedAt = fixtureTime, Issues = ["unscoped failure"] };
Check(ExposureSources.All.All(s => legacyUnknown.StateFor(s).IsStale && legacyUnknown.StateFor(s).LastSuccessfulAt is null), "unscoped legacy issues cannot prove any source normal");
var missingMetadata = new ExposureSnapshot { CollectedAt = fixtureTime, Sources = [new() { Source = ExposureSources.Network, IsStale = false }] };
Check(!missingMetadata.StateFor(ExposureSources.Network).IsStale && missingMetadata.StateFor(ExposureSources.Logins).IsStale, "missing explicit source metadata remains unknown");
var inconsistent = new ExposureSnapshot { CollectedAt = fixtureTime, Sources = [new() { Source = ExposureSources.Network, IsStale = false, LastSuccessfulAt = fixtureTime, Issues = ["partial"] }] };
Check(inconsistent.StateFor(ExposureSources.Network).IsStale && inconsistent.StateFor(ExposureSources.Network).LastSuccessfulAt is null, "issues override a falsely fresh status");
var oversized = new ExposureSnapshot
{
    CollectedAt = fixtureTime,
    Connections = Enumerable.Range(0, 8193).Select(i => networkItem with { LocalPort = 10000 + i, ProcessId = 900 }).ToArray(),
    LoginEvents = Enumerable.Range(0, 10001).Select(i => new LoginEventItem { RecordId = 1000 + i, Channel = "Security" }).ToArray(),
    Tunnels = Enumerable.Range(0, 129).Select(i => new FrpTunnelItem { Name = "cap-" + i }).ToArray()
}.RetainLastSuccessful(firstGood);
Check(oversized.Connections.Count == 8192 && oversized.LoginEvents.Count == 10000 && oversized.Tunnels.Count == 128, "retained evidence remains bounded for all sources");
Check(!oversized.Connections.Contains(networkItem) && !oversized.LoginEvents.Contains(security) && !oversized.Tunnels.Contains(tunnel), "fresh bounded rows take precedence over retained evidence");
Check(ExposureSources.All.All(s => !oversized.StateFor(s).IsStale && oversized.StateFor(s).LastSuccessfulAt == fixtureTime), "truncation alone does not stop fresh-source alerts");
Check(ExposureSources.All.All(s => oversized.StateFor(s).Notes.Any(i => i.Contains("有界采集上限", StringComparison.Ordinal))), "truncation coverage note survives bounding");
var expiredEvidence = new ExposureSnapshot { CollectedAt = firstGood.CollectedAt.AddHours(2).AddSeconds(1), Issues = ["fixture failure"] }.RetainLastSuccessful(firstGood);
Check(expiredEvidence.Connections.Count == 0 && expiredEvidence.LoginEvents.Count == 0 && expiredEvidence.Tunnels.Count == 0 && ExposureSources.All.All(s => expiredEvidence.StateFor(s).IsStale), "failed-source rows expire after two hours while failure remains visible");
var starts = 0;
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    await ExpectCancellation(() => new ExposureSnapshotService(_ => { starts++; return Network(default); }, Logins, Frp, TimeSpan.FromSeconds(1)).CaptureAsync(cancelled.Token), "pre-cancelled capture propagates cancellation");
}
Check(starts == 0, "pre-cancelled capture starts no providers");
var late = new TaskCompletionSource<NetworkConnectionParseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
var calls = 0;
var timed = new ExposureSnapshotService(_ => { calls++; return late.Task; }, Logins, Frp, TimeSpan.FromMilliseconds(40));
var timer = Stopwatch.StartNew();
var timedSnapshot = await timed.CaptureAsync();
Check(timer.Elapsed < TimeSpan.FromSeconds(2) && timedSnapshot.LoginEvents.Count == 1 && timedSnapshot.Issues.Any(), "total budget bounds noncooperative source while keeping successful peers");
Check((await timed.CaptureAsync()).Issues.Any() && calls == 1, "unfinished provider retains single-flight and no duplicate queries start");
late.SetResult(new([], []));
var released = false;
for (var attempt = 0; attempt < 100 && !released; attempt++)
{
    await Task.Delay(10);
    var resumed = await timed.CaptureAsync();
    released = calls == 2 && resumed.LoginEvents.Count == 1;
}
Check(released, "single-flight releases after late source settles");
var blocking = new TaskCompletionSource<NetworkConnectionParseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
var cancellable = new ExposureSnapshotService(_ => blocking.Task, Logins, Frp, TimeSpan.FromSeconds(10));
using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(40)))
    await ExpectCancellation(() => cancellable.CaptureAsync(cancellation.Token), "live external cancellation propagates before noncooperative provider settles");
blocking.SetResult(new([], []));
Check(await ExposureCommandRunner.ReadBoundedAsync(new StringReader("1234"), 4, default) == "1234", "bounded output reader accepts exact cap");
try { await ExposureCommandRunner.ReadBoundedAsync(new StringReader("12345"), 4, default); throw new InvalidOperationException("FAIL: bounded reader overflow"); }
catch (InvalidDataException) { passed++; }
Console.WriteLine($"ExposureProbe PASS: {passed} assertions; production telemetry sources compiled; fixture/delegate-only, no host collectors or remediation invoked.");
