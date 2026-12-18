using System.Text.Json;
using System.Text.RegularExpressions;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Deployment;

/// <summary>Reconciles application containers with Dashboard-managed telemetry or restart secrets.</summary>
internal sealed class ApplicationContainerCleanup(DashboardApiClient client, IWranglerCli wrangler, CloudflareDeployContext context)
{
    public async Task DeleteAsync(CloudflareContainerAnnotation annotation, ContainerSecretOwnership ownership, CancellationToken ct)
    {
        var worker = annotation.WorkerName;
        // Wrangler uses the lowercased Worker and class for the container name and image
        // repository when no explicit container name or Wrangler environment is configured.
        var name = $"{worker}-{annotation.ClassName}".ToLowerInvariant().Replace(' ', '-');
        if (!Regex.IsMatch(worker, @"\A[a-z0-9][a-z0-9_-]*\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9_-]*\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Invalid container Worker or image repository name.");

        var account = $"accounts/{Uri.EscapeDataString(context.AccountId)}";
        var script = $"{account}/workers/scripts/{worker}";
        var container = new OwnedContainerApplication(client, account, worker, name, annotation.BindingName, annotation.ClassName);
        var bindings = await ReadOwnedBindingsAsync().ConfigureAwait(false);
        if (bindings.ValueKind == JsonValueKind.Undefined)
            return;

        // A failed deploy may have pushed an image but never created the application.
        // Still require a local Durable Object and retain the Worker until images are gone.
        var ns = await container.ResolveNamespaceAsync(bindings, ct).ConfigureAwait(false);
        await container.RemoveAsync(bindings, ct).ConfigureAwait(false);
        await new DashboardImages(client, wrangler, context).RemoveAsync(worker, name, ct).ConfigureAwait(false);
        var current = await ReadOwnedBindingsAsync().ConfigureAwait(false);
        if (current.ValueKind == JsonValueKind.Undefined)
            return;
        if (ns != await container.ResolveNamespaceAsync(current, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The container Worker changed during cleanup. Verify its bindings before retrying.");

        // Never bypass Cloudflare's checks for other Workers referencing the namespace.
        await client.SendAsync(HttpMethod.Delete, script, null, ct, allowNotFound: true).ConfigureAwait(false);
        for (var attempt = 0; attempt < 16; attempt++)
        {
            if ((await ReadOwnedBindingsAsync().ConfigureAwait(false)).ValueKind == JsonValueKind.Undefined)
                return;
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"Could not verify removal of Worker '{worker}'. Retry destroy.");

        async Task<JsonElement> ReadOwnedBindingsAsync()
        {
            var settings = await client.SendAsync(HttpMethod.Get, $"{script}/settings", null, ct, allowNotFound: true).ConfigureAwait(false);
            if (settings.ValueKind == JsonValueKind.Undefined)
                return default;
            if (!settings.TryGetProperty("bindings", out var list) || list.ValueKind != JsonValueKind.Array ||
                !ownership.OwnsBindings(list))
                throw new InvalidOperationException($"Refusing to remove container Worker '{worker}'. Its Dashboard ownership marker is absent or differs.");
            return list;
        }
    }
}
