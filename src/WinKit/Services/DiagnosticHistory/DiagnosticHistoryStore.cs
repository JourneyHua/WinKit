using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinKit.Services;

public sealed record DiagnosticHistoryUsage(long Bytes, int Files, bool Enabled);
public sealed record DiagnosticHistoryExport(int DetailRecords, int AlertRecords, int SkippedRecords, int SkippedSegments = 0, bool LimitReached = false);
public sealed record DiagnosticHistoryEvent(DateTimeOffset Time, string State, AnomalyAlert Alert)
{
    public string StateText => State == "Resolved" ? "已解除" : "观察到";
    public string Title => Alert.Title;
    public string Detail => Alert.Detail;
    public string SeverityText => Alert.SeverityText;
}
public sealed record DiagnosticHistoryRead(IReadOnlyList<DiagnosticHistoryEvent> Events, int SkippedRecords, int SkippedSegments, bool LimitReached);
public sealed record DiagnosticHistoryReadLimits
{
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(30);
    public long InputBytes { get; init; } = 256L << 20;
    public int Records { get; init; } = 100_000;
    public int Segments { get; init; } = 1024;
}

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
        }
    }
    public IReadOnlyList<DiagnosticHistoryEvent> ReadRecentAlerts(int maximum = 200) => ReadRecentEvents(maximum).Events;
    public DiagnosticHistoryRead ReadRecentEvents(int maximum = 200, CancellationToken cancellationToken = default, DiagnosticHistoryReadLimits? limits = null)
    {
        var read = new ReadBudget(cancellationToken, limits);
        var result = new List<DiagnosticHistoryEvent>();
        using var snapshot = CaptureSnapshot("alert-", read);
        try
        {
            foreach (var file in snapshot.Files)
                foreach (var envelope in Read(file, read))
                {
                    var record = Deserialize<AlertRecord>(envelope);
                    read.Check();
                    if (record is null) { read.SkippedRecords++; continue; }
                    result.Add(new(record.Time, record.State, record.Alert));
                    // Bounded top-N collection; the ordering is the event time, never a GUID or the alert's LastSeen.
                    if (result.Count > 4096) result = result.OrderByDescending(e => e.Time).Take(2048).ToList();
                }
        }
        catch (HistoryBudgetException) { read.LimitReached = true; }
        return new(result.OrderByDescending(e => e.Time).Take(Math.Clamp(maximum, 1, 2048)).ToArray(), read.SkippedRecords, read.SkippedSegments, read.LimitReached);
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
    public DiagnosticHistoryExport ExportRedacted(string destinationPath, CancellationToken cancellationToken = default, DiagnosticHistoryReadLimits? limits = null)
    {
        var read = new ReadBudget(cancellationToken, limits);
        using var snapshot = CaptureSnapshot(null, read);
        var destination = Path.GetFullPath(destinationPath);
        MonitoringStorageSafety.CheckPath(destination);
        var key = RandomNumberGenerator.GetBytes(32);
        var details = 0; var alerts = 0;
        string Alias(string value) => Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value)))[..20];
        var created = false;
        try
        {
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            using var writer = new StreamWriter(output, new UTF8Encoding(false));
            writer.WriteLine(JsonSerializer.Serialize(new { format = "WinKit.Monitoring.Redacted.v1", redaction = "Fresh per-export aliases; no account, address, path, process name, title, detail or evidence text" }));
            try
            {
                foreach (var file in snapshot.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var envelope in Read(file, read))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (file.Name.StartsWith("detail-", StringComparison.Ordinal))
                        {
                            var record = Deserialize<DetailRecord>(envelope);
                            read.Check();
                            if (record is null) { read.SkippedRecords++; continue; }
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
                            read.Check();
                            if (record is null) { read.SkippedRecords++; continue; }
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
            }
            catch (HistoryBudgetException) { read.LimitReached = true; }
            read.CancellationToken.ThrowIfCancellationRequested();
            return new(details, alerts, read.SkippedRecords, read.SkippedSegments, read.LimitReached);
        }
        catch { if (created) { try { File.Delete(destination); } catch { } } throw; }
        finally { CryptographicOperations.ZeroMemory(key); }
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
    // Open handles pin each file's identity and a length boundary under the append lock. Appends remain allowed;
    // Clear/prune may unlink a segment while this reader finishes the captured prefix through its delete-shared handle.
    // No decryption, data copying or destination I/O occurs under _gate.
    private SegmentSet CaptureSnapshot(string? prefix, ReadBudget read)
    {
        var result = new SegmentSet();
        try
        {
            lock (_gate)
            {
                read.Check();
                MonitoringStorageSafety.CheckPath(_directory);
                if (!Directory.Exists(_directory)) return result;
                var files = new DirectoryInfo(_directory).EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly)
                    .Where(f => { read.Check(); return ParseBucket(f.Name) is not null && (prefix is null || f.Name.StartsWith(prefix, StringComparison.Ordinal)); })
                    .Take(read.MaximumSegments + 1).ToArray();
                if (files.Length > read.MaximumSegments) { read.SkippedSegments++; read.LimitReached = true; }
                long bytes = 0;
                foreach (var file in files.Take(read.MaximumSegments).OrderByDescending(f => ParseBucket(f.Name)).ThenByDescending(f => f.LastWriteTimeUtc))
                {
                    read.Check();
                    FileStream? stream = null;
                    try
                    {
                        MonitoringStorageSafety.CheckPath(file.FullName);
                        stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var length = stream.Length;
                        if (length > SegmentBytes + MaximumLineBytes) { stream.Dispose(); read.SkippedSegments++; continue; }
                        if (bytes + length > read.MaximumInputBytes) { stream.Dispose(); read.SkippedSegments++; read.LimitReached = true; continue; }
                        bytes += length;
                        result.Files.Add(new(file.Name, stream, length));
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { stream?.Dispose(); read.SkippedSegments++; }
                }
            }
            return result;
        }
        catch (HistoryBudgetException) { read.LimitReached = true; return result; }
        catch { result.Dispose(); throw; }
    }
    private static IEnumerable<Envelope?> Read(Segment file, ReadBudget read)
    {
        byte[]? bytes = null;
        try
        {
            bytes = new byte[checked((int)file.Length)];
            var offset = 0;
            while (offset < bytes.Length)
            {
                read.Check();
                var count = file.Stream.Read(bytes, offset, Math.Min(65536, bytes.Length - offset));
                if (count == 0) throw new EndOfStreamException();
                offset += count;
            }
        }
        catch (IOException) { bytes = null; read.SkippedSegments++; }
        if (bytes is null) yield break;
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            read.Check();
            if (read.RecordsRead++ >= read.MaximumRecords) throw new HistoryBudgetException();
            Envelope? result = null;
            if (Encoding.UTF8.GetByteCount(line) <= MaximumLineBytes)
                try { result = JsonSerializer.Deserialize<Envelope>(line); } catch (JsonException) { }
            // A marker for every invalid line preserves record-level skipped counts.
            yield return result is { Version: 1, Time: var time, Data.Length: > 0 and <= MaximumLineBytes } && time != default ? result : null;
        }
    }
    private T? Deserialize<T>(Envelope? envelope) where T : class
    {
        if (envelope is null) return null;
        byte[]? plaintext = null;
        try
        {
            plaintext = _protector.Unprotect(Convert.FromBase64String(envelope.Data));
            if (plaintext.Length > MaximumLineBytes) return null;
            var result = JsonSerializer.Deserialize<T>(plaintext);
            return result switch
            {
                AlertRecord alert when alert.Time == envelope.Time && ValidAlert(alert) => result,
                DetailRecord detail when detail.Time == envelope.Time && ValidDetail(detail) => result,
                _ => null
            };
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or Win32Exception or ArgumentException) { return null; }
        finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
    }
    private static bool Text(string? value, int maximum) => value is not null && value.Length <= maximum;
    private static bool ValidAlert(AlertRecord record) => record.Time != default && record.State is "Observed" or "Resolved"
        && record.Alert is { } a && a.Id is { Length: > 0 and <= 512 } && Enum.IsDefined(a.Severity)
        && Text(a.Title, 256) && Text(a.Detail, 2048) && Text(a.Source, 128)
        && a.FirstSeen != default && a.LastSeen >= a.FirstSeen && record.Time >= a.LastSeen
        && a.Evidence is { Count: <= 16 } && a.Evidence.All(e => Text(e, 1024));
    private static bool ValidDetail(DetailRecord record) => record.Time != default && record.ProcessCount >= 0
        && record.Processes is { Length: <= 256 } && record.Processes.Length <= record.ProcessCount
        && record.Processes.All(p => p is not null && p.ProcessId >= 0 && Text(p.Name, 128) && Text(p.ExecutablePath, 32768))
        && (record.System is null || record.System.Issues is { Count: <= 64 } && record.System.Issues.All(i => Text(i, 1024)))
        && record.Collectors is { Length: <= 64 } && record.Collectors.All(c => c is not null && Text(c.Source, 128))
        && record.Connections is { Length: <= 128 } && record.Connections.All(c => c is not null && Text(c.Protocol, 128) && Text(c.LocalAddress, 512) && Text(c.RemoteAddress, 512))
        && record.Logins is { Length: <= 128 } && record.Logins.All(e => e is not null && Text(e.SourceAddress, 512) && Text(e.Account, 512) && Text(e.LogonType, 512))
        && record.Tunnels is { Length: <= 64 } && record.Tunnels.All(t => t is not null && Text(t.Name, 512) && Text(t.Type, 128));
    private sealed record Segment(string Name, FileStream Stream, long Length);
    private sealed class SegmentSet : IDisposable
    {
        public List<Segment> Files { get; } = [];
        public void Dispose() { foreach (var file in Files) file.Stream.Dispose(); }
    }
    private sealed class HistoryBudgetException : Exception { }
    private sealed class ReadBudget
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly TimeSpan _duration;
        public readonly CancellationToken CancellationToken;
        public readonly long MaximumInputBytes;
        public readonly int MaximumRecords, MaximumSegments;
        public int SkippedRecords, SkippedSegments, RecordsRead;
        public bool LimitReached;
        public ReadBudget(CancellationToken token, DiagnosticHistoryReadLimits? limits)
        {
            limits ??= new(); CancellationToken = token;
            _duration = limits.Duration > TimeSpan.Zero && limits.Duration <= TimeSpan.FromSeconds(30) ? limits.Duration : TimeSpan.FromSeconds(30);
            MaximumInputBytes = Math.Clamp(limits.InputBytes, 1, 256L << 20);
            MaximumRecords = Math.Clamp(limits.Records, 1, 100_000); MaximumSegments = Math.Clamp(limits.Segments, 1, 1024);
        }
        public void Check() { CancellationToken.ThrowIfCancellationRequested(); if (_clock.Elapsed >= _duration) throw new HistoryBudgetException(); }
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
        // Details are expendable before alerts; only alert-only pressure can evict an in-retention alert.
        var files = Files().OrderBy(f => f.Name.StartsWith("alert-", StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(f => ParseBucket(f.Name)).ThenBy(f => f.CreationTimeUtc).ToArray();
        var bytes = files.Sum(f => f.Length);
        foreach (var file in files)
        {
            if (bytes <= _settings.HistoryMaxBytes) break;
            MonitoringStorageSafety.CheckPath(file.FullName); var size = file.Length; file.Delete(); bytes -= size;
        }
    }
    private static string KnownSource(string value) => value is "Processes" or "System" or "Exposure" or "Security" || ExposureSources.All.Contains(value) ? value : "Unknown";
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
