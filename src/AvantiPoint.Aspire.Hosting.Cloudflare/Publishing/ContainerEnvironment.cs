using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;

internal sealed record ContainerBindings(IReadOnlyList<string> Names, bool EnableForwardedHeaders)
{
    public int Count => Names.Count;
}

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
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await annotation.Callback(context).ConfigureAwait(false);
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
        var names = context.EnvironmentVariables.Keys
            .Where(key => !IsHostSetting(key) && !(enableForwardedHeaders && key == forwardedHeaders))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        return new(names, enableForwardedHeaders);
    }

    // The Dockerfile supplies the listener URL. Aspire's endpoint expressions refer to
    // infrastructure outside the Worker and must not become mandatory runtime bindings.
    private static bool IsHostSetting(string key)
        => key.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)
           || key.StartsWith("services__", StringComparison.OrdinalIgnoreCase)
           || key.Equals("HTTP_PORTS", StringComparison.OrdinalIgnoreCase)
           || key.Equals("HTTPS_PORTS", StringComparison.OrdinalIgnoreCase)
           || key.Equals("ASPNETCORE_HTTPS_PORT", StringComparison.OrdinalIgnoreCase)
           || (key.StartsWith("Kestrel__Endpoints__", StringComparison.OrdinalIgnoreCase)
               && key.EndsWith("__Url", StringComparison.OrdinalIgnoreCase))
           || key.Equals("ASPNETCORE_URLS", StringComparison.OrdinalIgnoreCase);
}
