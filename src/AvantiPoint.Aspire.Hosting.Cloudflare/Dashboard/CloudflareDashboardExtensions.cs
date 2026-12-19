using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AvantiPoint.Aspire.Hosting.Cloudflare;

/// <summary>Controls the deployed Dashboard. These options do not replace the local Aspire Dashboard.</summary>
public static class CloudflareDashboardExtensions
{
    /// <summary>Share this environment's deployed Dashboard with explicitly enrolled applications.</summary>
    [AspireExport("addSharedDashboard")]
    public static IResourceBuilder<SharedDashboardResource> AddSharedDashboard(
        this IResourceBuilder<CloudflareEnvironmentResource> environment, string name)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var host = environment.Resource;
        if (host.SharedDashboard is not null)
            throw new InvalidOperationException($"Environment '{host.Name}' already has a shared Dashboard.");
        if (!host.DashboardOptions.Enabled)
            throw new InvalidOperationException("Enable the Cloudflare Dashboard before sharing it.");

        var builder = environment.ApplicationBuilder;
        var dashboard = new SharedDashboardResource(name, host);
        var result = builder.AddResource(dashboard).ExcludeFromManifest();
        host.SharedDashboard = dashboard;
        if (builder.ExecutionContext.IsPublishMode)
            dashboard.ConfigureDeployment(builder);
        return result;
    }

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

    [AspireExport("withDashboardDomain")]
    public static IResourceBuilder<CloudflareEnvironmentResource> WithDashboardDomain(
        this IResourceBuilder<CloudflareEnvironmentResource> environment, string domain, string? ingestionDomain = null)
        => environment.WithDashboard(options =>
        {
            options.Domain = domain;
            options.IngestionDomain = ingestionDomain;
        });
}
