using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinKit.Services;

public sealed record DiagnosticHistoryUsage(long Bytes, int Files, bool Enabled);
public sealed record DiagnosticHistoryExport(int DetailRecords, int AlertRecords, int SkippedRecords);

/// <summary>Encrypted JSON-lines segments: at most 7 days of details, 30 days of alerts and 256 MiB total.
/// Export uses a separate allowlisted projection and a fresh pseudonym key; raw evidence is never exported.</summary>
public sealed class DiagnosticHistoryStore
{
    private const int SegmentBytes = 512 * 1024;
    private const int MaximumLineBytes = 512 * 1024;
    private readonly string _directory;
    private readonly IMonitoringDataProtector _protector;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _segments = new();
    private readonly Dictionary<string, (AnomalyAlert Alert, DateTimeOffset Written)> _lastAlerts = new();
    private MonitoringSettings _settings;

    public DiagnosticHistoryStore(string? directory = null, MonitoringSettings? settings = null, IMonitoringDataProtector? protector = null)
    {
        _directory = Path.GetFullPath(directory ?? Path.Combine(MonitoringSettingsStore.DefaultDirectory, "History"));
        _settings = (settings ?? new()).Normalize();
        _protector = protector ?? new MonitoringUserDataProtector();
    }
    public void UpdateSettings(MonitoringSettings settings) { lock (_gate) _settings = settings.Normalize(); }
    public DiagnosticHistoryUsage GetUsage()
    {
        lock (_gate) { var files = Files(); return new(files.Sum(f => f.Length), files.Length, _settings.HistoryEnabled); }
    }
    public void Append(MonitoringSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!_settings.HistoryEnabled) return;
            EnsureDirectory();
            PruneCore(snapshot.CapturedAt);
            // Store counters, not process command lines, file contents, tunnel configuration or arbitrary source dictionaries.
            var detail = new DetailRecord(snapshot.CapturedAt, snapshot.Processes.Count, snapshot.Processes.Count > 256,
                snapshot.Processes.OrderByDescending(p => p.CommitBytes).Take(256).ToArray(), snapshot.System,
                snapshot.Collectors.Select(c => new CollectorRecord(c.Source, c.LastSuccessfulAt, c.IsStale, c.TimedOut)).ToArray(),
                snapshot.Exposure?.Connections.Take(128).Select(c => new ConnectionRecord(c.Protocol, c.LocalAddress, c.LocalPort, c.RemoteAddress, c.RemotePort, c.ProcessId)).ToArray() ?? [],
                snapshot.Exposure?.LoginEvents.Take(128).Select(e => new LoginRecord(e.TimeCreated, e.EventId, e.SourceAddress, e.Account, e.LogonType)).ToArray() ?? [],
                snapshot.Exposure?.Tunnels.Take(64).Select(t => new TunnelRecord(t.Name, t.Type, t.LocalPort, t.RemotePort, t.ProcessId)).ToArray() ?? []);
            // Avoid persisting unbounded arbitrary issue strings inside the system record.
            detail = detail with { Processes = detail.Processes.Select(p => p with { Name = Clip(p.Name, 128), ExecutablePath = "" }).ToArray(),
                System = detail.System is { } system ? system with { Issues = [] } : null };
            Write("detail", snapshot.CapturedAt, detail);
            var activeIds = snapshot.Alerts.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var alert in snapshot.Alerts.Take(2048))
            {
                var changed = !_lastAlerts.TryGetValue(alert.Id, out var old) || old.Alert.Severity != alert.Severity || old.Alert.IsMuted != alert.IsMuted
                    || old.Alert.IsStale != alert.IsStale || snapshot.CapturedAt - old.Written >= TimeSpan.FromMinutes(1);
                if (!changed) continue;
                var bounded = alert with { Title = Clip(alert.Title, 256), Detail = Clip(alert.Detail, 2048), Evidence = alert.Evidence.Take(16).Select(e => Clip(e, 1024)).ToArray() };
                Write("alert", snapshot.CapturedAt, new AlertRecord(snapshot.CapturedAt, "Observed", bounded));
                _lastAlerts[alert.Id] = (bounded, snapshot.CapturedAt);
            }
            foreach (var id in _lastAlerts.Keys.Where(id => !activeIds.Contains(id)).ToArray())
            {
                var alert = _lastAlerts[id].Alert;
                Write("alert", snapshot.CapturedAt, new AlertRecord(snapshot.CapturedAt, "Resolved", alert));
                _lastAlerts.Remove(id);
            }
            PruneCore(snapshot.CapturedAt);
        }
    }
    public IReadOnlyList<AnomalyAlert> ReadRecentAlerts(int maximum = 200)
    {
        lock (_gate)
        {
            var result = new List<AnomalyAlert>();
            foreach (var file in Files().Where(f => f.Name.StartsWith("alert-", StringComparison.Ordinal))
                .OrderByDescending(f => ParseBucket(f.Name)).ThenByDescending(f => f.LastWriteTimeUtc))
            {
                var records = Read(file).Select(e => Deserialize<AlertRecord>(e)).Where(r => r is not null).Select(r => r!).Reverse();
                foreach (var record in records)
                {
                    result.Add(record.Alert);
                    if (result.Count >= Math.Clamp(maximum, 1, 2048)) return result;
                }
            }
            return result;
        }
    }
    public void Prune(DateTimeOffset utcNow) { lock (_gate) { if (Directory.Exists(_directory)) PruneCore(utcNow); } }
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var file in Files()) { MonitoringStorageSafety.CheckPath(file.FullName); file.Delete(); }
            _segments.Clear(); _lastAlerts.Clear();
        }
    }

    /// <summary>Creates a new file only. Counts and per-export aliases remain useful without disclosing identifiers or evidence text.</summary>
    public DiagnosticHistoryExport ExportRedacted(string destinationPath, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var destination = Path.GetFullPath(destinationPath);
            MonitoringStorageSafety.CheckPath(destination);
            var key = RandomNumberGenerator.GetBytes(32);
            var details = 0; var alerts = 0; var skipped = 0;
            string Alias(string value) => Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value)))[..20];
            var created = false;
            try
            {
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                using var writer = new StreamWriter(output, new UTF8Encoding(false));
                writer.WriteLine(JsonSerializer.Serialize(new { format = "WinKit.Monitoring.Redacted.v1", redaction = "Fresh per-export aliases; no account, address, path, process name, title, detail or evidence text" }));
                foreach (var file in Files().OrderBy(f => f.Name))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var envelope in Read(file))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (file.Name.StartsWith("detail-", StringComparison.Ordinal))
                        {
                            var record = Deserialize<DetailRecord>(envelope);
                            if (record is null) { skipped++; continue; }
                            writer.WriteLine(JsonSerializer.Serialize(new
                            {
                                kind = "detail", time = record.Time, processCount = record.ProcessCount, truncated = record.Truncated,
                                processes = record.Processes.Select(p => new { identity = Alias(p.Identity), handles = p.HandleCount, commit = p.CommitBytes, threads = p.ThreadCount, workingSet = p.WorkingSetBytes }),
                                system = record.System is null ? null : new { commit = record.System.CommitTotalBytes, limit = record.System.CommitLimitBytes, physicalAvailable = record.System.PhysicalAvailableBytes },
                                collectors = record.Collectors.Select(c => new { source = KnownSource(c.Source), c.LastSuccessfulAt, c.IsStale, c.TimedOut }),
                                connections = record.Connections.Select(c => new { protocol = KnownProtocol(c.Protocol), local = Alias(c.LocalAddress), c.LocalPort, remote = Alias(c.RemoteAddress), c.RemotePort, process = Alias(c.ProcessId.ToString(CultureInfo.InvariantCulture)) }),
                                logins = record.Logins.Select(e => new { e.Time, e.EventId, source = Alias(e.SourceAddress), account = Alias(e.Account), logonType = KnownLogonType(e.LogonType) }),
                                tunnels = record.Tunnels.Select(t => new { name = Alias(t.Name), type = KnownTunnelType(t.Type), t.LocalPort, t.RemotePort, process = Alias(t.ProcessId.ToString(CultureInfo.InvariantCulture)) })
                            }));
                            details++;
                        }
                        else
                        {
                            var record = Deserialize<AlertRecord>(envelope);
                            if (record is null) { skipped++; continue; }
                            var a = record.Alert;
                            var rule = a.Id.Split(':')[0];
                            // Rule IDs are generated internally; deny unexpected text rather than exporting arbitrary strings.
                            if (!KnownRule(rule)) rule = "other";
                            writer.WriteLine(JsonSerializer.Serialize(new { kind = "alert", time = record.Time, state = record.State is "Observed" or "Resolved" ? record.State : "Unknown", id = Alias(a.Id), rule, severity = Enum.IsDefined(a.Severity) ? a.Severity.ToString() : "Unknown",
                                a.FirstSeen, a.LastSeen, a.IsMuted, a.IsStale, process = a.ProcessId.HasValue ? Alias($"{a.ProcessId}:{a.ProcessStartTimeUtcTicks}") : null, evidenceCount = a.Evidence.Count }));
                            alerts++;
                        }
                    }
                }
                return new(details, alerts, skipped);
            }
            catch { if (created) { try { File.Delete(destination); } catch { } } throw; }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }

    private void Write<T>(string kind, DateTimeOffset time, T data)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(data);
        byte[] encrypted;
        try { encrypted = _protector.Protect(plaintext); } finally { CryptographicOperations.ZeroMemory(plaintext); }
        var line = JsonSerializer.Serialize(new Envelope(1, time, Convert.ToBase64String(encrypted))) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        if (bytes.Length > MaximumLineBytes || bytes.Length > _settings.HistoryMaxBytes) throw new InvalidDataException("单条监测历史超过容量上限，未保存该记录");
        var bucket = time.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
        if (!_segments.TryGetValue(kind, out var path) || !File.Exists(path) || !Path.GetFileName(path).StartsWith(kind + "-" + bucket, StringComparison.Ordinal) || new FileInfo(path).Length + bytes.Length > Math.Min(SegmentBytes, _settings.HistoryMaxBytes / 4))
            _segments[kind] = path = Path.Combine(_directory, $"{kind}-{bucket}-{Guid.NewGuid():N}.jsonl");
        MonitoringStorageSafety.CheckPath(path);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) stream.Write(bytes);
        TrimCapacity();
    }
    private IEnumerable<Envelope?> Read(FileInfo file)
    {
        MonitoringStorageSafety.CheckPath(file.FullName);
        // Segment size and the file-size guard bound ReadLine even if the file was externally corrupted.
        if (file.Length > SegmentBytes + MaximumLineBytes) throw new InvalidDataException("监测历史段超过允许大小");
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            Envelope? result = null;
            try { result = JsonSerializer.Deserialize<Envelope>(line); } catch (JsonException) { }
            // Preserve a skipped-record marker so corruption cannot abort a read or disappear from export counts.
            yield return result is { Version: 1, Data.Length: > 0 and <= MaximumLineBytes } ? result : null;
        }
    }
    private T? Deserialize<T>(Envelope? envelope) where T : class
    {
        if (envelope is null) return null;
        byte[]? plaintext = null;
        try { plaintext = _protector.Unprotect(Convert.FromBase64String(envelope.Data)); return JsonSerializer.Deserialize<T>(plaintext); }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or Win32Exception) { return null; }
        finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
    }
    private void EnsureDirectory() { MonitoringStorageSafety.CheckPath(_directory); Directory.CreateDirectory(_directory); }
    private FileInfo[] Files()
    {
        MonitoringStorageSafety.CheckPath(_directory);
        if (!Directory.Exists(_directory)) return [];
        return new DirectoryInfo(_directory).EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly).Where(f => ParseBucket(f.Name) is not null).ToArray();
    }
    private static DateTimeOffset? ParseBucket(string name)
    {
        var parts = name.Split('-');
        if (parts.Length != 3 || (parts[0] != "detail" && parts[0] != "alert") || parts[2].Length != 38 || !parts[2].EndsWith(".jsonl", StringComparison.Ordinal) || !Guid.TryParseExact(parts[2][..32], "N", out _)) return null;
        return DateTimeOffset.TryParseExact(parts[1], "yyyyMMddHH", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
    }
    private void PruneCore(DateTimeOffset now)
    {
        foreach (var file in Files())
        {
            var retention = file.Name.StartsWith("detail-", StringComparison.Ordinal) ? _settings.DetailRetentionDays : _settings.AlertRetentionDays;
            // Conservatively drop the entire boundary hour: retained content never exceeds the requested retention.
            if (ParseBucket(file.Name) < now.AddDays(-retention)) { MonitoringStorageSafety.CheckPath(file.FullName); file.Delete(); }
        }
        TrimCapacity();
    }
    private void TrimCapacity()
    {
        var files = Files().OrderBy(f => ParseBucket(f.Name)).ThenBy(f => f.CreationTimeUtc).ToArray();
        var bytes = files.Sum(f => f.Length);
        foreach (var file in files)
        {
            if (bytes <= _settings.HistoryMaxBytes) break;
            MonitoringStorageSafety.CheckPath(file.FullName); var size = file.Length; file.Delete(); bytes -= size;
        }
    }
    private static string KnownSource(string value) => value is "Processes" or "System" or "Exposure" or "Security" ? value : "Unknown";
    private static string KnownProtocol(string value) => value.ToUpperInvariant() is "TCP" or "UDP" or "TCPV4" or "TCPV6" or "UDPV4" or "UDPV6" ? value.ToUpperInvariant() : "Unknown";
    private static string KnownLogonType(string value)
    {
        // The collector displays known codes as "10 · 远程交互（RDP）". Export only the allowlisted code.
        var separator = value.IndexOf(" · ", StringComparison.Ordinal);
        var code = separator < 0 ? value : value[..separator];
        return code is "2" or "3" or "4" or "5" or "7" or "8" or "9" or "10" or "11" or "12" or "13" ? code : "Unknown";
    }
    private static string KnownTunnelType(string value) => value.ToLowerInvariant() is "tcp" or "udp" or "http" or "https" or "stcp" or "xtcp" or "sudp" or "tcpmux" ? value.ToLowerInvariant() : "Unknown";
    private static bool KnownRule(string value) => value is "process.handles" or "process.commit" or "process.threads" or "system.commit" or "system.physical" or "system.disk" or "security.firewall" or "security.defender" or "login.failures" or "login.success-after-failures" or "exposure.listener" or "exposure.frp" or "collector.unavailable" or "coverage";
    private static string Clip(string value, int length) => value.Length <= length ? value : value[..length];
    private sealed record Envelope(int Version, DateTimeOffset Time, string Data);
    private sealed record CollectorRecord(string Source, DateTimeOffset? LastSuccessfulAt, bool IsStale, bool TimedOut);
    private sealed record ConnectionRecord(string Protocol, string LocalAddress, int LocalPort, string RemoteAddress, int? RemotePort, int ProcessId);
    private sealed record LoginRecord(DateTimeOffset Time, int EventId, string SourceAddress, string Account, string LogonType);
    private sealed record TunnelRecord(string Name, string Type, int? LocalPort, int? RemotePort, int ProcessId);
    private sealed record DetailRecord(DateTimeOffset Time, int ProcessCount, bool Truncated, MonitoringProcessSample[] Processes, MonitoringSystemSample? System, CollectorRecord[] Collectors, ConnectionRecord[] Connections, LoginRecord[] Logins, TunnelRecord[] Tunnels);
    private sealed record AlertRecord(DateTimeOffset Time, string State, AnomalyAlert Alert);
}
