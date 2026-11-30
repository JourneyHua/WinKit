// TEST-ONLY dependencies for linking the production ExposureSnapshotService without querying this host.
namespace WinKit.Services;

internal sealed record NetworkConnectionParseResult(IReadOnlyList<NetworkConnectionItem> Items, IReadOnlyList<string> Issues);

internal sealed class NetworkConnectionCollector
{
    internal Task<NetworkConnectionParseResult> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new NetworkConnectionParseResult([], []));
    }
}

internal sealed class LoginEventCollector
{
    internal Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues)> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<(IReadOnlyList<LoginEventItem>, IReadOnlyList<string>)>(([], []));
    }
}

internal sealed class FrpConfigCollector
{
    internal Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues)> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<(IReadOnlyList<FrpTunnelItem>, IReadOnlyList<string>)>(([], []));
    }
}

internal static class ExposureCommandRunner
{
    internal static string DescribeFailure(Exception exception) => "Probe dependency stub";
}
