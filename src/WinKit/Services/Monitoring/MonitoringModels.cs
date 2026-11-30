using System.Text.Json.Serialization;

namespace WinKit.Services;

public enum AnomalySeverity { Information, Warning, Critical }

public sealed record AnomalyAlert
{
    public string Id { get; init; } = "";
    public AnomalySeverity Severity { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public IReadOnlyList<string> Evidence { get; init; } = Array.Empty<string>();
    public DateTimeOffset FirstSeen { get; init; }
    public DateTimeOffset LastSeen { get; init; }
    public string Source { get; init; } = "";
    public int? ProcessId { get; init; }
    public long? ProcessStartTimeUtcTicks { get; init; }
    public bool IsMuted { get; init; }
    public bool IsStale { get; init; }
    public string SeverityText => Severity switch { AnomalySeverity.Critical => "严重", AnomalySeverity.Warning => "注意", _ => "信息" };
}

public sealed record MonitoringProcessSample
{
    public int ProcessId { get; init; }
    public string Name { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public long? StartTimeUtcTicks { get; init; }
    public int? HandleCount { get; init; }
    public long? CommitBytes { get; init; }
    public int? ThreadCount { get; init; }
    public long? WorkingSetBytes { get; init; }
    // No trends are inferred when process start identity is inaccessible.
    [JsonIgnore] public string Identity => $"{ProcessId}:{StartTimeUtcTicks?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}";
}

public sealed record MonitoringProcessBatch
{
    public DateTimeOffset CollectedAt { get; init; }
    public IReadOnlyList<MonitoringProcessSample> Items { get; init; } = Array.Empty<MonitoringProcessSample>();
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
}

public sealed record MonitoringSystemSample
{
    public DateTimeOffset CollectedAt { get; init; }
    public long? CommitTotalBytes { get; init; }
    public long? CommitLimitBytes { get; init; }
    public long? PhysicalTotalBytes { get; init; }
    public long? PhysicalAvailableBytes { get; init; }
    public long? CommitAvailableBytes => CommitLimitBytes is > 0 && CommitTotalBytes is >= 0
        ? Math.Max(0, CommitLimitBytes.Value - CommitTotalBytes.Value) : null;
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
}

public sealed record MonitoringDiskSample
{
    public string Name { get; init; } = "";
    /// <summary>Windows volume GUID; a mount-point fallback is only used for supplied/legacy samples.</summary>
    public string VolumeId { get; init; } = "";
    public bool IsAvailable { get; init; } = true;
    [JsonIgnore] public string Identity => (string.IsNullOrWhiteSpace(VolumeId) ? Name : VolumeId).Trim().ToUpperInvariant();
    [JsonIgnore] public bool HasCapacity => IsAvailable && Identity.Length > 0 && TotalBytes > 0 && AvailableBytes >= 0 && AvailableBytes <= TotalBytes;
    public long TotalBytes { get; init; }
    public long AvailableBytes { get; init; }
}

public sealed record MonitoringSecuritySample
{
    public DateTimeOffset CollectedAt { get; init; }
    public bool? FirewallEnabled { get; init; }
    public bool? DefenderEnabled { get; init; }
    public IReadOnlyList<MonitoringDiskSample> Disks { get; init; } = Array.Empty<MonitoringDiskSample>();
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
}

public sealed record MonitoringCollectionState
{
    public string Source { get; init; } = "";
    public DateTimeOffset? AttemptedAt { get; init; }
    public DateTimeOffset? LastSuccessfulAt { get; init; }
    public bool IsStale { get; init; } = true;
    public bool IsRunning { get; init; }
    public bool TimedOut { get; init; }
    public string Error { get; init; } = "尚未采集";
}

public sealed record MonitoringSnapshot
{
    public bool IsMonitoringEnabled { get; init; } = true;
    public DateTimeOffset CapturedAt { get; init; }
    public IReadOnlyList<MonitoringProcessSample> Processes { get; init; } = Array.Empty<MonitoringProcessSample>();
    public IReadOnlyList<string> ProcessIssues { get; init; } = Array.Empty<string>();
    public MonitoringSystemSample? System { get; init; }
    public MonitoringSecuritySample? Security { get; init; }
    public ExposureSnapshot? Exposure { get; init; }
    public IReadOnlyList<MonitoringCollectionState> Collectors { get; init; } = Array.Empty<MonitoringCollectionState>();
    public IReadOnlyList<AnomalyAlert> Alerts { get; init; } = Array.Empty<AnomalyAlert>();
    /// <summary>Only newly observed or severity-upgraded, unmuted alerts. Repeated observations do not notify.</summary>
    public IReadOnlyList<AnomalyAlert> Notifications { get; init; } = Array.Empty<AnomalyAlert>();
    public string HistoryIssue { get; init; } = "";
    public bool IsSourceFresh(string source) => StateFor(source) is { IsStale: false };
    public MonitoringCollectionState? StateFor(string source)
    {
        if (Collectors.FirstOrDefault(c => c.Source == source) is { } known) return known;
        if (!ExposureSources.All.Contains(source) || Exposure is null) return null;
        var aggregate = Collectors.FirstOrDefault(c => c.Source == "Exposure");
        var state = Exposure.StateFor(source);
        return new()
        {
            Source = source, AttemptedAt = state.AttemptedAt, LastSuccessfulAt = state.LastSuccessfulAt,
            IsStale = aggregate is null || aggregate.IsStale || state.IsStale,
            IsRunning = aggregate?.IsRunning ?? false, TimedOut = aggregate?.TimedOut ?? false,
            Error = string.Join("；", state.Issues.Take(4))
        };
    }
}

/// <summary>All methods must be read-only. The coordinator cancels and quarantines a timed-out task until it finishes.</summary>
public interface IMonitoringCollector
{
    Task<MonitoringProcessBatch> CaptureProcessesAsync(CancellationToken cancellationToken);
    Task<MonitoringSystemSample> CaptureSystemAsync(CancellationToken cancellationToken);
    Task<ExposureSnapshot> CaptureExposureAsync(CancellationToken cancellationToken);
    Task<MonitoringSecuritySample> CaptureSecurityAsync(CancellationToken cancellationToken);
}
