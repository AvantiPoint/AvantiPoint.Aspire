using System.Runtime.CompilerServices;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests;

internal sealed class TestResourceSource : IResourceSource
{
    public IReadOnlyList<ResourceSnapshot> Resources { get; set; } = [];
    public int Executions { get; private set; }
    public string? LogResource { get; private set; }
    public string? Error { get; set; }
    public TaskCompletionSource LogClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<ResourceSnapshot>> GetSnapshotAsync(CancellationToken cancellationToken) =>
        Error is null ? Task.FromResult(Resources) : throw new InvalidOperationException(Error);

    public async IAsyncEnumerable<ConsoleLine> WatchLogsAsync(string name, bool suppressFollow,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            LogResource = name;
            yield return new ConsoleLine("First message", false, DateTimeOffset.UnixEpoch) { Sequence = 72 };
            yield return new ConsoleLine("Error " + ResourceEndpoint.Key, true, DateTimeOffset.UnixEpoch.AddSeconds(1)) { Sequence = 73 };
            if (!suppressFollow)
                await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        finally
        {
            LogClosed.TrySetResult();
        }
    }

    public Task<bool> ExecuteAsync(string name, string command, CancellationToken cancellationToken)
    {
        Executions++;
        return Task.FromResult(name == "api" && command == "restart");
    }
}
