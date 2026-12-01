namespace WinKit.Services;

/// <summary>Only rule configuration. Never place passwords, tokens, remote credentials or raw commands here.</summary>
public sealed record MonitoringSettings
{
    public bool Enabled { get; init; } = true;
    public int SampleIntervalSeconds { get; init; } = 5;
    public int ExposureIntervalSeconds { get; init; } = 30;
    public int SecurityIntervalSeconds { get; init; } = 120;
    public int CollectionTimeoutSeconds { get; init; } = 8;
    public int HandleWarning { get; init; } = 10_000;
    public int HandleCritical { get; init; } = 30_000;
    public long CommitWarningBytes { get; init; } = 1L << 30;
    public long CommitCriticalBytes { get; init; } = 4L << 30;
    public int ThreadWarning { get; init; } = 256;
    public int ThreadCritical { get; init; } = 512;
    public int GrowthSamples { get; init; } = 6;
    public int GrowthWindowSeconds { get; init; } = 180;
    public double GrowthRatio { get; init; } = 0.5;
    public double SpikeRatio { get; init; } = 1.0;
    public int HandleGrowthMinimum { get; init; } = 1_000;
    public long CommitGrowthMinimumBytes { get; init; } = 256L << 20;
    public int ThreadGrowthMinimum { get; init; } = 64;
    public double CommitUsedWarningRatio { get; init; } = 0.85;
    public double CommitUsedCriticalRatio { get; init; } = 0.95;
    public long PhysicalAvailableWarningBytes { get; init; } = 512L << 20;
    public double DiskAvailableWarningRatio { get; init; } = 0.10;
    public double DiskAvailableCriticalRatio { get; init; } = 0.03;
    public int LoginFailureCount { get; init; } = 5;
    public int LoginWindowSeconds { get; init; } = 300;
    public int LoginCorrelationSeconds { get; init; } = 600;
    public bool HistoryEnabled { get; init; } = true;
    public int DetailRetentionDays { get; init; } = 7;
    public int AlertRetentionDays { get; init; } = 30;
    public long HistoryMaxBytes { get; init; } = 256L << 20;
    /// <summary>Exact executable paths. Name-only matches could hide an unrelated executable.</summary>
    public string[] WhitelistedProcessPaths { get; init; } = [];
    public string[] WhitelistedSourceAddresses { get; init; } = [];
    /// <summary>Exact alert IDs or rule IDs (for example process.handles). Muting suppresses notifications, not evidence.</summary>
    public string[] MutedRules { get; init; } = [];
    public DateTimeOffset? MuteUntil { get; init; }

    public MonitoringSettings Normalize()
    {
        static double Ratio(double value, double fallback, double min, double max) => Math.Clamp(double.IsFinite(value) ? value : fallback, min, max);
        static string[] Entries(string[]? values) => (values ?? []).Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim()).Where(v => v.Length <= 512).Distinct(StringComparer.OrdinalIgnoreCase).Take(512).ToArray();
        var handles = Math.Clamp(HandleWarning, 1, 10_000_000);
        var commit = Math.Clamp(CommitWarningBytes, 1L << 20, 1L << 50);
        var threads = Math.Clamp(ThreadWarning, 1, 1_000_000);
        var commitRatio = Ratio(CommitUsedWarningRatio, .85, .01, 1);
        var diskRatio = Ratio(DiskAvailableWarningRatio, .10, .001, .99);
        return this with
        {
            SampleIntervalSeconds = Math.Clamp(SampleIntervalSeconds, 1, 300),
            ExposureIntervalSeconds = Math.Clamp(ExposureIntervalSeconds, 5, 3600),
            SecurityIntervalSeconds = Math.Clamp(SecurityIntervalSeconds, 30, 3600),
            CollectionTimeoutSeconds = Math.Clamp(CollectionTimeoutSeconds, 1, 120),
            HandleWarning = handles, HandleCritical = Math.Clamp(HandleCritical, handles, 10_000_000),
            CommitWarningBytes = commit, CommitCriticalBytes = Math.Clamp(CommitCriticalBytes, commit, 1L << 50),
            ThreadWarning = threads, ThreadCritical = Math.Clamp(ThreadCritical, threads, 1_000_000),
            GrowthSamples = Math.Clamp(GrowthSamples, 3, 60), GrowthWindowSeconds = Math.Clamp(GrowthWindowSeconds, 10, 3600),
            GrowthRatio = Ratio(GrowthRatio, .5, .01, 100), SpikeRatio = Ratio(SpikeRatio, 1, .01, 100),
            HandleGrowthMinimum = Math.Clamp(HandleGrowthMinimum, 1, 10_000_000),
            CommitGrowthMinimumBytes = Math.Clamp(CommitGrowthMinimumBytes, 1L << 20, 1L << 50),
            ThreadGrowthMinimum = Math.Clamp(ThreadGrowthMinimum, 1, 1_000_000),
            CommitUsedWarningRatio = commitRatio, CommitUsedCriticalRatio = Ratio(CommitUsedCriticalRatio, .95, commitRatio, 1),
            PhysicalAvailableWarningBytes = Math.Clamp(PhysicalAvailableWarningBytes, 1L << 20, 1L << 50),
            DiskAvailableWarningRatio = diskRatio, DiskAvailableCriticalRatio = Ratio(DiskAvailableCriticalRatio, .03, .001, diskRatio),
            LoginFailureCount = Math.Clamp(LoginFailureCount, 2, 10_000),
            LoginWindowSeconds = Math.Clamp(LoginWindowSeconds, 10, 86_400),
            LoginCorrelationSeconds = Math.Clamp(LoginCorrelationSeconds, 10, 86_400),
            DetailRetentionDays = Math.Clamp(DetailRetentionDays, 1, 7), AlertRetentionDays = Math.Clamp(AlertRetentionDays, 1, 30),
            HistoryMaxBytes = Math.Clamp(HistoryMaxBytes, 4096, 256L << 20),
            WhitelistedProcessPaths = Entries(WhitelistedProcessPaths), WhitelistedSourceAddresses = Entries(WhitelistedSourceAddresses),
            MutedRules = Entries(MutedRules)
        };
    }
}
