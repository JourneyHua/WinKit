namespace WinKit.Services;

/// <summary>Four independent, single-flight read-only collectors. Construction never starts collection.
/// The callback runs on a worker; UI callers must marshal it to their dispatcher.</summary>
public sealed class MonitorService : IDisposable, IAsyncDisposable
{
    private readonly Action<MonitoringSnapshot> _onUpdated;
    private readonly IMonitoringCollector _collector;
    private readonly AnomalyRuleEngine _rules = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _startGate = new();
    private readonly Slot<MonitoringProcessBatch> _processes = new("Processes");
    private readonly Slot<MonitoringSystemSample> _system = new("System");
    private readonly Slot<ExposureSnapshot> _exposure = new("Exposure", (current, previous) => current.RetainLastSuccessful(previous));
    private readonly Slot<MonitoringSecuritySample> _security = new("Security");
    private MonitoringSettings _settings;
    private MonitoringSnapshot _latest = new();
    private Task? _loop;
    private int _settingsDirty;
    private volatile bool _disposed;
    public MonitoringSnapshot Latest => Volatile.Read(ref _latest);
    public MonitoringSettings Settings => Volatile.Read(ref _settings).Normalize();
    public DiagnosticHistoryStore History { get; }

    public MonitorService(Action<MonitoringSnapshot> onUpdated, MonitoringSettings? settings = null)
        : this(onUpdated, new MonitoringWindowsCollector(), settings) { }

    public MonitorService(Action<MonitoringSnapshot> onUpdated, IMonitoringCollector collector, MonitoringSettings? settings = null,
        DiagnosticHistoryStore? history = null, Func<DateTimeOffset>? utcNow = null)
    {
        _onUpdated = onUpdated ?? throw new ArgumentNullException(nameof(onUpdated));
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        _settings = (settings ?? new()).Normalize();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _latest = new() { IsMonitoringEnabled = _settings.Enabled };
        History = history ?? new DiagnosticHistoryStore(settings: _settings);
    }
    public void Start()
    {
        lock (_startGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lifetime.IsCancellationRequested) throw new InvalidOperationException("已停止的监测实例不能再次启动，请创建新实例");
            _loop ??= Task.Run(RunAsync);
        }
    }
    public void UpdateSettings(MonitoringSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = settings.Normalize();
        Volatile.Write(ref _settings, normalized);
        History.UpdateSettings(normalized);
        Interlocked.Exchange(ref _settingsDirty, 1);
        if (!normalized.Enabled) CancelCollectors();
    }

    /// <summary>Waits for the currently due bounded collections. Cancelling this waiter does not stop resident monitoring; use StopAsync.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var step = await StepAsync(startDue: true, linked.Token).ConfigureAwait(false);
        if (step.Pending.Length > 0) await Task.WhenAll(step.Pending).WaitAsync(linked.Token).ConfigureAwait(false);
        await StepAsync(startDue: false, linked.Token).ConfigureAwait(false);
    }

    private async Task<(Task[] Pending, TimeSpan Delay)> StepAsync(bool startDue, CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var settings = Volatile.Read(ref _settings);
            var timeout = TimeSpan.FromSeconds(settings.CollectionTimeoutSeconds);
            var light = TimeSpan.FromSeconds(settings.SampleIntervalSeconds);
            var slow = TimeSpan.FromSeconds(settings.ExposureIntervalSeconds);
            var securityInterval = TimeSpan.FromSeconds(settings.SecurityIntervalSeconds);
            var changed = Interlocked.Exchange(ref _settingsDirty, 0) != 0;
            changed |= _processes.Consume() | _system.Consume() | _exposure.Consume() | _security.Consume();
            var now = _utcNow();
            if (startDue && settings.Enabled)
            {
                changed |= _processes.StartIfDue(_collector.CaptureProcessesAsync, now, light, timeout, _lifetime.Token, _utcNow);
                changed |= _system.StartIfDue(_collector.CaptureSystemAsync, now, light, timeout, _lifetime.Token, _utcNow);
                changed |= _exposure.StartIfDue(_collector.CaptureExposureAsync, now, slow, timeout, _lifetime.Token, _utcNow);
                changed |= _security.StartIfDue(_collector.CaptureSecurityAsync, now, securityInterval, timeout, _lifetime.Token, _utcNow);
            }
            var pending = new[] { _processes.Completion, _system.Completion, _exposure.Completion, _security.Completion }
                .Where(t => t is { IsCompleted: false }).Select(t => t!).ToArray();
            if (changed && !_disposed && !_lifetime.IsCancellationRequested)
            {
                var snapshot = new MonitoringSnapshot
                {
                    IsMonitoringEnabled = settings.Enabled, CapturedAt = now, Processes = _processes.Value?.Items ?? Array.Empty<MonitoringProcessSample>(),
                    ProcessIssues = _processes.Value?.Issues ?? Array.Empty<string>(), System = _system.Value, Exposure = ExposureForPublication(now, slow), Security = _security.Value,
                    Collectors = CollectionStates(now, light, slow, securityInterval)
                };
                var evaluation = _rules.Evaluate(snapshot, settings);
                snapshot = snapshot with { Alerts = evaluation.Alerts, Notifications = evaluation.Notifications };
                // Record successful observations, not every scheduler wake-up or collection-start transition.
                if (_processes.ConsumedSuccess || _system.ConsumedSuccess || _exposure.ConsumedSuccess || _security.ConsumedSuccess || snapshot.Notifications.Count > 0)
                {
                    try { History.Append(snapshot); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { snapshot = snapshot with { HistoryIssue = $"监测历史保存失败：{ex.GetType().Name}。当前监测继续，未回退到明文。" }; }
                }
                else if (!string.IsNullOrEmpty(Latest.HistoryIssue)) snapshot = snapshot with { HistoryIssue = Latest.HistoryIssue };
                Volatile.Write(ref _latest, snapshot);
                try { _onUpdated(snapshot); } catch { }
            }
            var delay = settings.Enabled ? new[] { _processes.UntilDue(now, light), _system.UntilDue(now, light), _exposure.UntilDue(now, slow), _security.UntilDue(now, securityInterval), TimeSpan.FromSeconds(1) }.Min() : TimeSpan.FromSeconds(1);
            return (pending, delay < TimeSpan.FromMilliseconds(25) ? TimeSpan.FromMilliseconds(25) : delay);
        }
        finally { _refreshGate.Release(); }
    }

    // A failed or quarantined task may never produce another value. Apply the evidence age bound
    // at publication as well as on successful captures, without advancing its observation time.
    private ExposureSnapshot? ExposureForPublication(DateTimeOffset now, TimeSpan interval)
    {
        if (_exposure.Value is not { } exposure || !_exposure.Status(now, interval).IsStale) return _exposure.Value;
        var states = ExposureSources.All.Select(source => exposure.StateFor(source) with { IsStale = true }).ToArray();
        bool Expired(string source) => states.First(s => s.Source == source).LastSuccessfulAt is not { } last
            || now < last || now - last > ExposureSnapshot.RetainedEvidenceMaximumAge;
        return new()
        {
            CollectedAt = exposure.CollectedAt, Sources = states, Issues = exposure.Issues,
            Connections = Expired(ExposureSources.Network) ? [] : exposure.Connections,
            LoginEvents = Expired(ExposureSources.Logins) ? [] : exposure.LoginEvents,
            Tunnels = Expired(ExposureSources.Frp) ? [] : exposure.Tunnels
        };
    }

    private IReadOnlyList<MonitoringCollectionState> CollectionStates(DateTimeOffset now, TimeSpan light, TimeSpan slow, TimeSpan securityInterval)
    {
        var aggregate = _exposure.Status(now, slow);
        if (_exposure.Value is not { } exposure)
            return [_processes.Status(now, light), _system.Status(now, light), aggregate, _security.Status(now, securityInterval)];
        var sources = ExposureSources.All.Select(source =>
        {
            var state = exposure.StateFor(source);
            return new MonitoringCollectionState
            {
                Source = source, AttemptedAt = aggregate.IsStale ? aggregate.AttemptedAt : state.AttemptedAt,
                LastSuccessfulAt = state.LastSuccessfulAt, IsStale = aggregate.IsStale || state.IsStale,
                IsRunning = aggregate.IsRunning, TimedOut = aggregate.TimedOut,
                Error = aggregate.IsStale ? aggregate.Error : string.Join("；", state.Issues.Take(4))
            };
        }).ToArray();
        var incomplete = sources.Any(s => s.IsStale);
        var summary = aggregate with
        {
            IsStale = incomplete,
            LastSuccessfulAt = sources.All(s => s.LastSuccessfulAt.HasValue) ? sources.Min(s => s.LastSuccessfulAt) : null,
            Error = incomplete && string.IsNullOrEmpty(aggregate.Error) ? "部分来源数据不完整，详见分源状态；未确认恢复正常" : aggregate.Error
        };
        return new[] { _processes.Status(now, light), _system.Status(now, light), summary, _security.Status(now, securityInterval) }.Concat(sources).ToArray();
    }

    private async Task RunAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                var step = await StepAsync(startDue: true, _lifetime.Token).ConfigureAwait(false);
                // Completion wakes publication immediately; next attempts remain anchored to start time, not collection duration.
                await Task.WhenAny(step.Pending.Append(Task.Delay(step.Delay, _lifetime.Token))).ConfigureAwait(false);
                _lifetime.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var last = Latest with { CapturedAt = _utcNow(), HistoryIssue = $"监测协调器发生 {ex.GetType().Name}，稍后继续采集" };
                if (!_disposed) { Volatile.Write(ref _latest, last); try { _onUpdated(last); } catch { } }
                try { await Task.Delay(TimeSpan.FromSeconds(5), _lifetime.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
    }
    public async Task StopAsync()
    {
        _lifetime.Cancel(); CancelCollectors();
        Task? loop; lock (_startGate) loop = _loop;
        if (loop is not null) await loop.ConfigureAwait(false);
        // A hung native operation is quarantined, not awaited by shutdown.
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try { _processes.Consume(); _system.Consume(); _exposure.Consume(); _security.Consume(); }
        finally { _refreshGate.Release(); }
    }
    public void Dispose()
    {
        lock (_startGate) { if (_disposed) return; _disposed = true; _lifetime.Cancel(); }
        CancelCollectors();
    }
    public async ValueTask DisposeAsync() { Dispose(); await StopAsync().ConfigureAwait(false); }
    private void CancelCollectors() { _processes.Cancel(); _system.Cancel(); _exposure.Cancel(); _security.Cancel(); }

    private sealed class Slot<T>(string source, Func<T, T?, T>? retain = null) where T : class
    {
        private Task<T>? _raw;
        private Task<Outcome>? _completion;
        private CancellationTokenSource? _cancellation;
        private DateTimeOffset? _lastAttempt, _lastSuccess;
        private bool _failed, _timedOut;
        private string _error = "尚未采集";
        public T? Value { get; private set; }
        public bool ConsumedSuccess { get; private set; }
        public Task? Completion => _completion;
        public bool Consume()
        {
            ConsumedSuccess = false;
            if (_completion is not { IsCompletedSuccessfully: true }) return false;
            var outcome = _completion.Result;
            _completion = null; _failed = outcome.Value is null; _timedOut = outcome.TimedOut; _error = outcome.Error;
            if (outcome.Value is { } value) { Value = retain is null ? value : retain(value, Value); _lastSuccess = outcome.CompletedAt; ConsumedSuccess = true; }
            return true;
        }
        public bool StartIfDue(Func<CancellationToken, Task<T>> capture, DateTimeOffset now, TimeSpan interval, TimeSpan timeout, CancellationToken lifetime, Func<DateTimeOffset> utcNow)
        {
            if (_completion is not null || _raw is { IsCompleted: false }) return false;
            if (_lastAttempt.HasValue && now >= _lastAttempt.Value && now - _lastAttempt.Value < interval) return false;
            lifetime.ThrowIfCancellationRequested();
            _lastAttempt = now;
            if (!_failed) _error = "";
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _cancellation = cancellation;
            // Isolate even a collector which blocks synchronously before returning its Task.
            var raw = Task.Run(() => capture(cancellation.Token), CancellationToken.None);
            _raw = raw;
            _completion = CompleteAsync(raw, cancellation, timeout, lifetime, utcNow);
            return true;
        }
        private static async Task<Outcome> CompleteAsync(Task<T> raw, CancellationTokenSource cancellation, TimeSpan timeout, CancellationToken lifetime, Func<DateTimeOffset> utcNow)
        {
            try
            {
                var value = await raw.WaitAsync(timeout, lifetime).ConfigureAwait(false);
                return new(value ?? throw new InvalidOperationException("采集器返回空值"), false, "", utcNow());
            }
            catch (TimeoutException) { cancellation.Cancel(); return new(null, true, "采集超时，保留上次数据", utcNow()); }
            catch (OperationCanceledException) { cancellation.Cancel(); return new(null, false, "采集已取消，保留上次数据", utcNow()); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return new(null, false, $"{ex.GetType().Name}：采集失败，保留上次数据", utcNow()); }
            finally
            {
                // Observe/dispose only when the actual task exits. Its late result can never replace last-successful data.
                _ = raw.ContinueWith(t => { _ = t.Exception; cancellation.Dispose(); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        public MonitoringCollectionState Status(DateTimeOffset now, TimeSpan interval) => new()
        {
            Source = source, AttemptedAt = _lastAttempt, LastSuccessfulAt = _lastSuccess, IsRunning = _completion is not null || _raw is { IsCompleted: false },
            IsStale = _failed || !_lastSuccess.HasValue || now < _lastSuccess.Value || now - _lastSuccess.Value > interval + interval, TimedOut = _timedOut, Error = _error
        };
        public TimeSpan UntilDue(DateTimeOffset now, TimeSpan interval) => _completion is not null || _raw is { IsCompleted: false } ? TimeSpan.FromSeconds(1)
            : !_lastAttempt.HasValue || now < _lastAttempt.Value ? TimeSpan.Zero : _lastAttempt.Value + interval - now;
        public void Cancel() { try { _cancellation?.Cancel(); } catch (ObjectDisposedException) { } }
        private sealed record Outcome(T? Value, bool TimedOut, string Error, DateTimeOffset CompletedAt);
    }
}
