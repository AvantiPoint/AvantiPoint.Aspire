using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Deployment;

/// <summary>Links a container application to an already verified Worker via its local Durable Object.</summary>
internal sealed class OwnedContainerApplication(
    DashboardApiClient client, string account, string workerName, string applicationName, string bindingName, string className)
{
    public async Task<string> ResolveNamespaceAsync(JsonElement bindings, CancellationToken ct)
    {
        var binding = bindings.ValueKind == JsonValueKind.Array
            ? bindings.EnumerateArray().SingleOrDefault(b => Text(b, "type") == "durable_object_namespace"
                && Text(b, "name") == bindingName && Text(b, "class_name") == className
                && (Text(b, "script_name") is null || Text(b, "script_name") == workerName)) : default;
        var id = Text(binding, "namespace_id");
        if (binding.ValueKind != JsonValueKind.Undefined && string.IsNullOrEmpty(id))
        {
            // Some versions of the script settings API omit the namespace ID.
            var namespaces = await client.SendAsync(HttpMethod.Get, $"{account}/workers/durable_objects/namespaces?per_page=1000", null, ct).ConfigureAwait(false);
            id = Text(namespaces.EnumerateArray().SingleOrDefault(n => Text(n, "script") == workerName &&
                Text(n, "class") == className), "id");
        }
        return !string.IsNullOrWhiteSpace(id) ? id :
            throw new InvalidOperationException($"Could not verify the local Durable Object binding for Worker '{workerName}'.");
    }

    public async Task<JsonElement> ReadAsync(JsonElement bindings, CancellationToken ct)
    {
        var applications = await client.SendAsync(HttpMethod.Get,
            $"{account}/containers/applications?name={Uri.EscapeDataString(applicationName)}", null, ct).ConfigureAwait(false);
        var application = applications.EnumerateArray().SingleOrDefault(a => Text(a, "name") == applicationName);
        if (application.ValueKind == JsonValueKind.Undefined)
            return default;
        var id = await ResolveNamespaceAsync(bindings, ct).ConfigureAwait(false);
        if (!application.TryGetProperty("durable_objects", out var linked) || Text(linked, "namespace_id") != id)
            throw new InvalidOperationException($"Container '{applicationName}' is not bound to this Worker's Durable Object.");
        return application;
    }

    public async Task RemoveAsync(JsonElement bindings, CancellationToken ct)
    {
        var app = await ReadAsync(bindings, ct).ConfigureAwait(false);
        if (app.ValueKind == JsonValueKind.Undefined)
            return;
        if (!Guid.TryParseExact(Text(app, "id"), "D", out var id))
            throw new InvalidOperationException("Cloudflare returned an invalid container application ID.");
        await client.SendAsync(HttpMethod.Delete, $"{account}/containers/applications/{id:D}", null, ct,
            allowNotFound: true).ConfigureAwait(false);
        for (var attempt = 0; attempt < 16; attempt++)
        {
            if ((await ReadAsync(bindings, ct).ConfigureAwait(false)).ValueKind == JsonValueKind.Undefined)
                return;
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"Could not verify removal of container '{applicationName}'. Retry destroy.");
    }

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
}
