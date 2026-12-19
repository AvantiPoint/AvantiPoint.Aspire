using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;

internal sealed record ContainerBindings(
    IReadOnlyList<string> Names, bool EnableForwardedHeaders,
    ContainerTelemetry? Telemetry = null, string? RestartWorker = null, bool EnableInMemoryRetry = false)
{
    public int Count => Names.Count;
}
