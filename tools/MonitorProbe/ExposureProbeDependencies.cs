// TEST-ONLY dependencies for linking the production ExposureSnapshotService without querying this host.
namespace WinKit.Services;

internal sealed record NetworkConnectionParseResult(IReadOnlyList<NetworkConnectionItem> Items, IReadOnlyList<string> Issues)
{ public IReadOnlyList<string> Notes { get; init; } = []; }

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
    internal Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<(IReadOnlyList<LoginEventItem>, IReadOnlyList<string>, IReadOnlyList<string>)>(([], [], []));
    }
}

internal sealed class FrpConfigCollector
{
    internal Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<(IReadOnlyList<FrpTunnelItem>, IReadOnlyList<string>, IReadOnlyList<string>)>(([], [], []));
    }
}

internal static class ExposureCommandRunner
{
    internal static string DescribeFailure(Exception exception) => "Probe dependency stub";
}
