namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

public interface IResourceSource
{
    Task<IReadOnlyList<ResourceSnapshot>> GetSnapshotAsync(CancellationToken cancellationToken);

    IAsyncEnumerable<ConsoleLine> WatchLogsAsync(string name, bool suppressFollow, CancellationToken cancellationToken);

    Task<bool> ExecuteAsync(string name, string command, CancellationToken cancellationToken);
}
