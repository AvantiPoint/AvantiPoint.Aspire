using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;

/// <summary>Collects Worker binding names without resolving connection strings or other values.</summary>
internal static class ContainerEnvironment
{
    public static async Task<ContainerBindings> CollectBindingNamesAsync(
        IResource resource, DistributedApplicationExecutionContext executionContext, CancellationToken cancellationToken)
    {
        if (resource is not IResourceWithEnvironment)
        {
            return new([], false);
        }

        var context = new EnvironmentCallbackContext(executionContext, resource, cancellationToken: cancellationToken);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await callback.Callback(context).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Application callbacks can include values in their exceptions; do not copy them into build logs.
                throw new InvalidOperationException(
                    $"Could not discover runtime binding names for '{resource.Name}'. Review the AppHost environment configuration.");
            }
        }

        // Aspire adds this literal for HTTP projects during publish. Reproduce the framework
        // default in the shim without serializing any application-provided values.
        const string forwardedHeaders = "ASPNETCORE_FORWARDEDHEADERS_ENABLED";
        var enableForwardedHeaders = context.EnvironmentVariables.TryGetValue(forwardedHeaders, out var value)
            && value is "true";
        var annotation = resource.Annotations.OfType<CloudflareContainerAnnotation>().LastOrDefault();
        var dashboard = executionContext.IsPublishMode ? annotation?.Environment.Dashboard : null;
        // Aspire enables in-memory retry on .NET projects in both run and publish mode.
        // Reproduce only that known literal. An override still requires a runtime binding.
        const string retry = "OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY";
        var enableInMemoryRetry = context.EnvironmentVariables.TryGetValue(retry, out var retryMode)
            && retryMode is "in_memory";
        var names = context.EnvironmentVariables.Keys
            .Where(key => !IsHostSetting(key) && !(enableForwardedHeaders && key == forwardedHeaders)
                && !(enableInMemoryRetry && key == retry))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        if (names.Contains(ContainerTelemetry.IngestionSecret, StringComparer.OrdinalIgnoreCase) ||
            names.Contains(ContainerTelemetry.RestartSecret, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The application environment uses a reserved Cloudflare Dashboard binding name.");

        // An explicit OTLP destination and its authentication must be treated as a unit.
        // Never inject our shared headers into a user-selected destination, even for one signal.
        // Discard only the local Dashboard's exporter bundle. Independent signal
        // settings, config files and SDK opt-outs still govern deployment.
        if (IsLocalDashboardExporter(context.EnvironmentVariables))
            names.RemoveAll(key => key is "OTEL_EXPORTER_OTLP_ENDPOINT" or "OTEL_EXPORTER_OTLP_PROTOCOL" or "OTEL_EXPORTER_OTLP_HEADERS");
        ContainerTelemetry? telemetry = null;
        if (dashboard is { TelemetryEnabled: true, AutomaticTelemetry: true })
        {
            if (dashboard.OverrideTelemetry)
                names.RemoveAll(IsOtlpSetting);
            if (!names.Any(IsOtlpSetting))
                telemetry = ContainerTelemetry.Create(dashboard.IngestionEndpoint, resource.Name,
                    dashboard.ApplicationName, dashboard.EnvironmentName);
        }
        if (executionContext.IsPublishMode && annotation is not null)
        {
            // Capture dependencies while the unresolved callback results are available.
            // The inventory must not invoke application callbacks a second time.
            try
            {
                annotation.PublishedBindingReferences = annotation.Environment.DashboardOptions.Enabled
                    ? DashboardInventoryBuilder.BindingReferences(context.EnvironmentVariables.Values, annotation.Environment)
                    : [];
                annotation.PublishedBindingNames = names;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Could not discover runtime binding references for '{resource.Name}'.");
            }
        }
        return new(names, enableForwardedHeaders, telemetry, dashboard?.AllowRestart == true ? annotation!.WorkerName : null, enableInMemoryRetry);
    }

    private static bool IsLocalDashboardExporter(IDictionary<string, object> variables)
    {
        if (!variables.TryGetValue("OTEL_EXPORTER_OTLP_ENDPOINT", out var endpoint) ||
            endpoint is not string literal || !Uri.TryCreate(literal, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            return false;
        if (variables.TryGetValue("OTEL_EXPORTER_OTLP_PROTOCOL", out var protocol) &&
            protocol is not ("grpc" or "http/protobuf" or "http/json"))
            return false;
        return !variables.TryGetValue("OTEL_EXPORTER_OTLP_HEADERS", out var headers) ||
            (headers is string value && value.StartsWith("x-otlp-api-key=", StringComparison.OrdinalIgnoreCase) && !value.Contains(','));
    }

    private static bool IsOtlpSetting(string key)
        => key.StartsWith("OTEL_EXPORTER_OTLP_", StringComparison.OrdinalIgnoreCase)
           || key.Equals("OTEL_SDK_DISABLED", StringComparison.OrdinalIgnoreCase)
           || key.Equals("OTEL_CONFIG_FILE", StringComparison.OrdinalIgnoreCase)
           || key.Equals("OTEL_EXPERIMENTAL_CONFIG_FILE", StringComparison.OrdinalIgnoreCase);

    // The Dockerfile supplies the listener URL. Aspire's endpoint expressions refer to
    // infrastructure outside the Worker and must not become mandatory runtime bindings.
    private static bool IsHostSetting(string key)
        => key.StartsWith("services__", StringComparison.OrdinalIgnoreCase)
           || key.Equals("HTTP_PORTS", StringComparison.OrdinalIgnoreCase)
           || key.Equals("HTTPS_PORTS", StringComparison.OrdinalIgnoreCase)
           || key.Equals("ASPNETCORE_HTTPS_PORT", StringComparison.OrdinalIgnoreCase)
           || (key.StartsWith("Kestrel__Endpoints__", StringComparison.OrdinalIgnoreCase)
               && key.EndsWith("__Url", StringComparison.OrdinalIgnoreCase))
           || key.Equals("ASPNETCORE_URLS", StringComparison.OrdinalIgnoreCase);
}
