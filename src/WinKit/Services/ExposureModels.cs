namespace WinKit.Services;

public sealed class ExposureSnapshot
{
    public DateTimeOffset CollectedAt { get; init; }
    public IReadOnlyList<NetworkConnectionItem> Connections { get; init; } = [];
    public IReadOnlyList<LoginEventItem> LoginEvents { get; init; } = [];
    public IReadOnlyList<FrpTunnelItem> Tunnels { get; init; } = [];
    public IReadOnlyList<string> Issues { get; init; } = [];
    /// <summary>Completeness is independent for sockets, login channels and frpc evidence. Missing metadata with Issues is unknown.</summary>
    public IReadOnlyList<ExposureCollectionState> Sources { get; init; } = [];
    /// <summary>Longer than the maximum 3600 s exposure interval, so one failed round never blanks the last known evidence.</summary>
    internal static readonly TimeSpan RetainedEvidenceMaximumAge = TimeSpan.FromHours(2);

    public ExposureCollectionState StateFor(string source)
    {
        var state = Sources.FirstOrDefault(s => s.Source == source) ?? new()
        {
            Source = source, AttemptedAt = CollectedAt,
            // Compatibility for complete, issue-free callers. Unscoped issues cannot prove any source complete.
            IsStale = Sources.Count > 0 || Issues.Count > 0,
            LastSuccessfulAt = Sources.Count == 0 && Issues.Count == 0 ? CollectedAt : null,
            Issues = Issues.Count > 0 ? Issues : Sources.Count > 0 ? ["来源完整性未知"] : []
        };
        bool? truncated = source switch
        {
            ExposureSources.Network => Connections.Count > 8192,
            ExposureSources.Logins => LoginEvents.Count > 10000,
            ExposureSources.Frp => Tunnels.Count > 128,
            _ => null
        };
        // A row cap only limits coverage and is explained as a note; collection failures (Issues) or an unknown source make it stale.
        if (truncated == true) state = state with { Notes = state.Notes.Append("来源记录超过有界采集上限，覆盖不完整").ToArray() };
        if (truncated is null || state.Issues.Count > 0)
            return state with { IsStale = true, LastSuccessfulAt = state.IsStale ? state.LastSuccessfulAt : null,
                Issues = truncated is null ? state.Issues.Append("未知采集来源").ToArray() : state.Issues };
        return state.IsStale ? state : state with { LastSuccessfulAt = state.LastSuccessfulAt ?? CollectedAt };
    }

    internal ExposureSnapshot RetainLastSuccessful(ExposureSnapshot? previous)
    {
        var states = ExposureSources.All.Select(source =>
        {
            var state = StateFor(source);
            return state.IsStale ? state with { LastSuccessfulAt = state.LastSuccessfulAt ?? previous?.StateFor(source).LastSuccessfulAt } : state;
        }).ToArray();
        var issues = states.Where(s => s.IsStale).Select(s =>
            $"{s.Source} 数据不完整或过期；保留已知证据，最后完整成功：{s.LastSuccessfulAt?.ToString("O") ?? "尚无"}，不能据此确认异常已解除")
            .Concat(Issues).Concat(states.SelectMany(s => s.Issues)).Distinct(StringComparer.Ordinal).Take(64).ToArray();
        return new()
        {
            CollectedAt = CollectedAt, Sources = states, Issues = issues,
            Connections = Retain(Connections, previous?.Connections, ExposureSources.Network,
                c => $"{c.Protocol}|{c.LocalAddress}|{c.LocalPort}|{c.RemoteAddress}|{c.RemotePort}|{c.ProcessId}|{c.ProcessStartTimeUtcTicks}", 8192),
            LoginEvents = Retain(LoginEvents, previous?.LoginEvents, ExposureSources.Logins,
                e => e.RecordId.HasValue ? $"{e.Channel}|{e.RecordId}" : $"{e.Channel}|{e.EventId}|{e.TimeCreated:O}|{e.SourceAddress}|{e.Account}|{e.LogonType}|{e.Outcome}|{e.Workstation}|{e.ProcessName}", 10000),
            Tunnels = Retain(Tunnels, previous?.Tunnels, ExposureSources.Frp,
                t => $"{t.ProcessId}|{t.ProcessStartTimeUtcTicks}|{t.ConfigPath}|{t.Name}", 128)
        };

        // Current rows always win. Earlier rows only fill the remaining capacity of a stale source, and only for a bounded
        // time after its last complete success, so retained evidence can neither evict nor indefinitely outlive new data.
        IReadOnlyList<T> Retain<T>(IReadOnlyList<T> current, IReadOnlyList<T>? old, string source, Func<T, string> key, int maximum)
        {
            var state = states.First(s => s.Source == source);
            var retain = state.IsStale && old is not null && state.LastSuccessfulAt is { } last && CollectedAt - last <= RetainedEvidenceMaximumAge;
            return (retain ? current.Take(maximum).Concat(old!.Take(maximum)) : current.Take(maximum)).DistinctBy(key).Take(maximum).ToArray();
        }
    }
}

public static class ExposureSources
{
    public const string Network = "Exposure.Network";
    public const string Logins = "Exposure.Logins";
    public const string Frp = "Exposure.Frp";
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(new[] { Network, Logins, Frp });
}

public sealed record ExposureCollectionState
{
    public string Source { get; init; } = "";
    public DateTimeOffset AttemptedAt { get; init; }
    public DateTimeOffset? LastSuccessfulAt { get; init; }
    public bool IsStale { get; init; } = true;
    public IReadOnlyList<string> Issues { get; init; } = [];
    /// <summary>Explained coverage limits (row caps, missing rights, unreadable PID identity) that do not make the source stale.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>One local socket table row. A TCP session's direction is unknown without independent evidence.</summary>
public sealed record NetworkConnectionItem
{
    public string Protocol { get; init; } = "";
    public string LocalAddress { get; init; } = "";
    public int LocalPort { get; init; }
    public string RemoteAddress { get; init; } = "";
    public int? RemotePort { get; init; }
    public string State { get; init; } = "";
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = "";
    public string ProcessPath { get; init; } = "";
    public string Direction { get; init; } = "Unknown";
    public string Evidence { get; init; } = "";
    public long? ProcessStartTimeUtcTicks { get; init; }
    public string LocalEndpoint => Endpoint(LocalAddress, LocalPort);
    public string RemoteEndpoint => RemotePort.HasValue ? Endpoint(RemoteAddress, RemotePort.Value) : "未知 / 未指定";
    private static string Endpoint(string address, int port) => address.Contains(':') ? $"[{address}]:{port}" : $"{address}:{port}";
}

public sealed class LoginEventItem
{
    public DateTimeOffset TimeCreated { get; init; }
    public int EventId { get; init; }
    public long? RecordId { get; init; }
    public string Channel { get; init; } = "Security";
    public string Provider { get; init; } = "";
    public string SourceAddress { get; init; } = "";
    public string Account { get; init; } = "";
    public string LogonType { get; init; } = "";
    public string Outcome { get; init; } = "";
    public string Workstation { get; init; } = "";
    public string ProcessName { get; init; } = "";
    /// <summary>Allowlisted named XML fields only; no positional event properties or raw event messages.</summary>
    public IReadOnlyDictionary<string, string> Fields { get; init; } = new Dictionary<string, string>();
}

public sealed record FrpTunnelItem
{
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    public string LocalAddress { get; init; } = "";
    public int? LocalPort { get; init; }
    public int? RemotePort { get; init; }
    public string ConfigPath { get; init; } = "";
    public string ConfigFingerprint { get; init; } = "";
    public string Format { get; init; } = "";
    public string Evidence { get; init; } = "";
    public string FrpcPath { get; init; } = "";
    public int ProcessId { get; init; }
    public long? ProcessStartTimeUtcTicks { get; init; }
    public bool Enabled { get; init; }
    /// <summary>Live process identity, explicit config path, and unchanged disk fingerprint matched. Does not prove loaded content/server acceptance.</summary>
    public bool ConfirmedProcessConfig { get; init; }
    public string ServerAddress { get; init; } = "";
    public string EntryEndpoint { get; init; } = "";
    public string RuntimeStatus { get; init; } = "未验证服务器接受或公网可达";
}
