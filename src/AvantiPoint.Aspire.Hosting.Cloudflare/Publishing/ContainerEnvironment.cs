using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;

/// <summary>Collects Worker binding names without resolving connection strings or other values.</summary>
internal static class ContainerEnvironment
{
    public static async Task<IReadOnlyList<string>> CollectBindingNamesAsync(
        IResource resource, DistributedApplicationExecutionContext executionContext, CancellationToken cancellationToken)
    {
        if (resource is not IResourceWithEnvironment)
        {
            return [];
        }

        var context = new EnvironmentCallbackContext(executionContext, resource, cancellationToken: cancellationToken);
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await annotation.Callback(context).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Application callbacks can include values in their exceptions; do not copy them into build logs.
                throw new InvalidOperationException(
                    $"Could not discover runtime binding names for '{resource.Name}'. Review the AppHost environment configuration.");
            }
        }

        return context.EnvironmentVariables.Keys
            .Where(key => !IsLocalOnly(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsLocalOnly(string key)
        => key.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)
           || key.StartsWith("services__", StringComparison.OrdinalIgnoreCase)
           || key.Equals("ASPNETCORE_URLS", StringComparison.OrdinalIgnoreCase);
}
