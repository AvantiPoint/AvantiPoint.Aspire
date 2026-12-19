using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.AppContainers;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Azure;

/// <summary>Enroll selected Container Apps in the Dashboard hosted on Cloudflare.</summary>
public static class AzureDashboardExtensions
{
    /// <summary>
    /// Call after WithComputeEnvironment. The Container Apps environment's managed Dashboard
    /// is disabled. An optional public health path enables read-only HTTPS observations.
    /// </summary>
    [AspireExport("withSharedDashboard")]
    public static IResourceBuilder<T> WithSharedDashboard<T>(this IResourceBuilder<T> application,
        IResourceBuilder<SharedDashboardResource> dashboard, string? healthPath = null, string endpointName = "http")
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(dashboard);
        if (healthPath is not null && !AzureContainerAppEndpoint.IsHealthPath(healthPath))
            throw new ArgumentException("Use a public health path such as /health, without query parameters.", nameof(healthPath));

        var builder = application.ApplicationBuilder;
        var shared = dashboard.Resource;
        if (!ReferenceEquals(builder, dashboard.ApplicationBuilder) ||
            application.Resource.Annotations.OfType<SharedDashboardMember>().Any())
            throw new InvalidOperationException("Enroll a resource in one Dashboard belonging to the same AppHost.");

        if (!builder.ExecutionContext.IsPublishMode)
            return application;

#pragma warning disable ASPIRECOMPUTE002
        if (application.Resource.GetComputeEnvironment() is not AzureContainerAppEnvironmentResource azure)
            throw new InvalidOperationException("Assign the application to an Azure Container Apps environment with WithComputeEnvironment first.");
        var endpoint = application.GetEndpoint(endpointName);
        var url = endpoint.Exists && endpoint.EndpointAnnotation.IsExternal
            ? azure.GetEndpointPropertyExpression(endpoint.Property(EndpointProperty.Url)) : null;
#pragma warning restore ASPIRECOMPUTE002
        if (healthPath is not null && url is null)
            throw new InvalidOperationException("An HTTPS health probe needs an external Container Apps endpoint.");

        builder.CreateResourceBuilder(azure).WithDashboard(false);
        var member = new SharedDashboardMember(azure, url, healthPath);
        shared.Members.Add(application.Resource, member);
        application.Resource.Annotations.Add(member);
        application.WithReferenceRelationship(shared);

        // Register last so explicit exporter settings on either side of this call win.
        // Never attach our bearer header to a user-supplied exporter endpoint.
        builder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            application.WithEnvironment(ConfigureExporter);
            return Task.CompletedTask;
        });
        return application;

        void ConfigureExporter(EnvironmentCallbackContext context)
        {
            var options = shared.Parent.DashboardOptions;
            if (!options.TelemetryEnabled || !options.AutomaticTelemetry) return;
            var variables = context.EnvironmentVariables;
            // The destination and its credential must be configured as a pair.
            if (!options.OverrideTelemetry && variables.Keys.Any(IsExporterSetting)) return;
            if (options.OverrideTelemetry)
                foreach (var key in variables.Keys.Where(IsExporterSetting).ToArray()) variables.Remove(key);
            variables["OTEL_EXPORTER_OTLP_ENDPOINT"] = shared.Endpoint;
            variables["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            variables["OTEL_EXPORTER_OTLP_HEADERS"] = shared.Headers;
            variables.TryAdd("OTEL_SERVICE_NAME", application.Resource.Name);
            variables.TryAdd("OTEL_RESOURCE_ATTRIBUTES", shared.Attributes);
        }
    }

    private static bool IsExporterSetting(string key) =>
        key.StartsWith("OTEL_EXPORTER_OTLP_", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("OTEL_SDK_DISABLED", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("OTEL_CONFIG_FILE", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("OTEL_EXPERIMENTAL_CONFIG_FILE", StringComparison.OrdinalIgnoreCase);
}
