namespace WinKit.Services;

/// <summary>One bounded read-only snapshot; individual collector failures remain visible without discarding successful sources.</summary>
public sealed class ExposureSnapshotService
{
    private readonly Func<CancellationToken, Task<NetworkConnectionParseResult>> _network;
    private readonly Func<CancellationToken, Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)>> _logins;
    private readonly Func<CancellationToken, Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)>> _frp;
    private readonly TimeSpan _timeout;
    private readonly Func<DateTimeOffset> _utcNow;
    private ExposureSnapshot? _latest;
    private readonly SemaphoreSlim _singleFlight = new(1, 1);

    public ExposureSnapshotService() : this(new NetworkConnectionCollector().CaptureAsync,
        new LoginEventCollector().CaptureAsync, new FrpConfigCollector().CaptureAsync, TimeSpan.FromSeconds(12)) { }

    internal ExposureSnapshotService(
        Func<CancellationToken, Task<NetworkConnectionParseResult>> network,
        Func<CancellationToken, Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues)>> logins,
        Func<CancellationToken, Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues)>> frp,
        TimeSpan timeout, Func<DateTimeOffset>? utcNow = null)
        : this(network, Adapt(logins), Adapt(frp), timeout, utcNow) { }

    private static Func<CancellationToken, Task<(IReadOnlyList<T> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)>> Adapt<T>(
        Func<CancellationToken, Task<(IReadOnlyList<T> Items, IReadOnlyList<string> Issues)>> source) => async ct =>
    {
        var result = await source(ct).ConfigureAwait(false);
        return (result.Items, result.Issues, []);
    };

    internal ExposureSnapshotService(
        Func<CancellationToken, Task<NetworkConnectionParseResult>> network,
        Func<CancellationToken, Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)>> logins,
        Func<CancellationToken, Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)>> frp,
        TimeSpan timeout, Func<DateTimeOffset>? utcNow = null)
    {
        _network = network;
        _logins = logins;
        _frp = frp;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _timeout = timeout > TimeSpan.Zero ? timeout : throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public async Task<ExposureSnapshot> CaptureAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await _singleFlight.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new ExposureSnapshot { CollectedAt = _utcNow(), Issues = ["上一轮网络/登录/frpc 采集尚未结束，本轮未重复启动"] }
                .RetainLastSuccessful(Volatile.Read(ref _latest));
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var pending = new List<Task>();
        try
        {
            var network = ReadNetworkAsync();
            var logins = ReadLoginsAsync();
            var frp = ReadFrpAsync();
            await Task.WhenAll(network, logins, frp).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var networkResult = await network.ConfigureAwait(false);
            var loginResult = await logins.ConfigureAwait(false);
            var frpResult = await frp.ConfigureAwait(false);
            var collectedAt = _utcNow();
            var result = new ExposureSnapshot
            {
                CollectedAt = collectedAt,
                Connections = networkResult.Items,
                LoginEvents = loginResult.Items,
                Tunnels = frpResult.Items,
                Sources = [State(ExposureSources.Network, networkResult.Issues, networkResult.Notes), State(ExposureSources.Logins, loginResult.Issues, loginResult.Notes),
                    State(ExposureSources.Frp, frpResult.Issues, frpResult.Notes)],
                Issues = networkResult.Issues.Concat(loginResult.Issues).Concat(frpResult.Issues).Distinct(StringComparer.Ordinal).ToArray()
            }.RetainLastSuccessful(Volatile.Read(ref _latest));
            Volatile.Write(ref _latest, result);
            return result;

            // Only collection failures make a source stale; explained coverage limits (notes) keep it current.
            ExposureCollectionState State(string source, IReadOnlyList<string> issues, IReadOnlyList<string> notes) => new()
            {
                Source = source, AttemptedAt = collectedAt, IsStale = issues.Count > 0,
                LastSuccessfulAt = issues.Count == 0 ? collectedAt : null, Issues = issues, Notes = notes
            };
        }
        finally
        {
            deadline.Cancel();
            // If an underlying provider ignores cancellation, keep single-flight until it actually settles.
            _ = ReleaseWhenSettledAsync(pending, deadline);
        }

        async Task<NetworkConnectionParseResult> ReadNetworkAsync()
        {
            try
            {
                var task = _network(deadline.Token);
                pending.Add(task);
                return await task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) { return new([], [$"网络采集不可用：{ExposureCommandRunner.DescribeFailure(exception)}"]); }
        }

        async Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)> ReadLoginsAsync()
        {
            try
            {
                var task = _logins(deadline.Token);
                pending.Add(task);
                return await task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) { return ([], [$"登录采集不可用：{ExposureCommandRunner.DescribeFailure(exception)}"], []); }
        }

        async Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)> ReadFrpAsync()
        {
            try
            {
                var task = _frp(deadline.Token);
                pending.Add(task);
                return await task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) { return ([], [$"frpc 采集不可用：{ExposureCommandRunner.DescribeFailure(exception)}"], []); }
        }
    }

    private async Task ReleaseWhenSettledAsync(IEnumerable<Task> pending, CancellationTokenSource deadline)
    {
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception) { /* Observe late provider faults; collection failures are already represented in Issues. */ }
        finally { deadline.Dispose(); _singleFlight.Release(); }
    }
}
