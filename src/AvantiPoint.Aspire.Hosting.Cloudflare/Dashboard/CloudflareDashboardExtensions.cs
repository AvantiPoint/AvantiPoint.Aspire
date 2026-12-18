using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AvantiPoint.Aspire.Hosting.Cloudflare;

/// <summary>Controls the deployed Dashboard. These options do not replace the local Aspire Dashboard.</summary>
public static class CloudflareDashboardExtensions
{
    [AspireExport("withDashboard")]
    public static IResourceBuilder<CloudflareEnvironmentResource> WithDashboard(
        this IResourceBuilder<CloudflareEnvironmentResource> environment, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(environment);
        environment.Resource.DashboardOptions.Enabled = enabled;
        return environment;
    }

    [AspireExport("configureDashboard", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<CloudflareEnvironmentResource> WithDashboard(
        this IResourceBuilder<CloudflareEnvironmentResource> environment, Action<CloudflareDashboardOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(configure);
        environment.Resource.DashboardOptions.Enabled = true;
        configure(environment.Resource.DashboardOptions);
        return environment;
    }

    [AspireExport("withDashboardVersion")]
    public static IResourceBuilder<CloudflareEnvironmentResource> WithDashboardVersion(
        this IResourceBuilder<CloudflareEnvironmentResource> environment, string version)
        => environment.WithDashboard(options => options.Version = version);

    [AspireExport("withDashboardDomain")]
    public static IResourceBuilder<CloudflareEnvironmentResource> WithDashboardDomain(
        this IResourceBuilder<CloudflareEnvironmentResource> environment, string domain, string? ingestionDomain = null)
        => environment.WithDashboard(options =>
        {
            options.Domain = domain;
            options.IngestionDomain = ingestionDomain;
        });
}
