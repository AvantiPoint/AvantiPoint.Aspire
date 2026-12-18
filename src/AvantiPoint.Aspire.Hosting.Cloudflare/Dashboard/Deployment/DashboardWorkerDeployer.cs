using System.Text.Json;
using System.Text.RegularExpressions;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Logging;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Deployment;

/// <summary>Applies the generated Worker and its single, namespace-bound container application.</summary>
internal sealed class DashboardWorkerDeployer(
    DashboardApiClient client, IWranglerCli wrangler, CloudflareDeployContext context, ILogger logger)
{
    private const string Owner = "CF_DASHBOARD_OWNER";
    private static readonly string[] ManagedSecrets =
        ["OTLP_KEY", "OTLP_PREVIOUS_KEY", "RESOURCE_READ_TOKEN", "RESOURCE_COMMAND_TOKEN", "FORWARD_AUTHORIZATION"];

    private string Account => $"accounts/{Uri.EscapeDataString(context.AccountId)}";
    private string Script(string name) => $"{Account}/workers/scripts/{name}";

    public async Task CheckOwnershipAsync(string workerName, CancellationToken ct)
        => _ = await ReadOwnedWorkerAsync(workerName, ct).ConfigureAwait(false);

    public async Task DeployAsync(string workerName, string directory, IReadOnlyDictionary<string, string> secrets,
        bool hasContainer, CancellationToken ct)
    {
        var existing = await ReadOwnedWorkerAsync(workerName, ct).ConfigureAwait(false);
        var customDomain = await CheckConfigAsync(workerName, directory, hasContainer, ct).ConfigureAwait(false);
        if (hasContainer)
        {
            await ReadOwnedContainerAsync(workerName, existing, ct).ConfigureAwait(false);
        }

        // Wrangler deploy uploads the secrets and script together. Wrangler builds and rolls
        // out a new image for the same application when the Docker context changes.
        await WorkerSecretDeployment.DeployAsync(wrangler, context, directory, secrets, ct).ConfigureAwait(false);
        var bindings = await WaitForWorkerAsync(workerName, present: true, ct).ConfigureAwait(false);

        // A secrets file is additive. Never leave an old command credential or expired
        // rotation key on the deployed Worker, or touch unrelated secrets.
        if (hasContainer)
        {
            foreach (var name in ManagedSecrets)
            {
                if (!secrets.ContainsKey(name) && HasBinding(existing, name, "secret_text"))
                {
                    await client.SendAsync(HttpMethod.Delete, $"{Script(workerName)}/secrets/{name}", null, ct,
                        allowNotFound: true).ConfigureAwait(false);
                }
            }

            await WaitForContainerAsync(workerName, bindings, present: true, ct).ConfigureAwait(false);
        }
        await ConfigureRoutesAsync(workerName, customDomain, ct).ConfigureAwait(false);
        logger.LogInformation("Deployed Dashboard Worker {Worker}.", workerName);
    }

    public async Task DeleteAsync(string workerName, bool hasContainer, CancellationToken ct)
    {
        var bindings = await ReadOwnedWorkerAsync(workerName, ct).ConfigureAwait(false);
        if (bindings.ValueKind == JsonValueKind.Undefined)
        {
            // Never infer ownership from a container or repository name alone.
            return;
        }

        if (hasContainer)
        {
            var app = await ReadOwnedContainerAsync(workerName, bindings, ct).ConfigureAwait(false);
            if (app.ValueKind != JsonValueKind.Undefined)
            {
                var id = Text(app, "id");
                if (!Guid.TryParse(id, out _))
                {
                    throw new InvalidOperationException("Cloudflare returned an invalid Dashboard container application ID.");
                }
                await client.SendAsync(HttpMethod.Delete, $"{Account}/containers/applications/{id}", null, ct,
                    allowNotFound: true).ConfigureAwait(false);
                await WaitForContainerAsync(workerName, bindings, present: false, ct).ConfigureAwait(false);
            }

            // Keep the Worker and its version history until registry cleanup succeeds so
            // an interrupted destroy can retry without losing proof of image ownership.
            await new DashboardImages(client, wrangler, context).RemoveAsync(workerName, ct).ConfigureAwait(false);
        }
        if ((await ReadOwnedWorkerAsync(workerName, ct).ConfigureAwait(false)).ValueKind != JsonValueKind.Undefined)
        {
            // Remove only the exact hostname recorded in this Worker's deployed bindings.
            if (PublicHost(workerName, bindings) is { } hostname && !IsWorkersDev(hostname))
            {
                var domain = await FindDomainAsync(workerName, hostname, ct).ConfigureAwait(false);
                if (domain.ValueKind != JsonValueKind.Undefined)
                {
                    var id = Text(domain, "id");
                    if (id is not { Length: 32 } || !id.All(char.IsAsciiHexDigit))
                        throw new InvalidOperationException("Cloudflare returned an invalid Worker domain ID.");
                    await client.SendAsync(HttpMethod.Delete, $"{Account}/workers/domains/{id}", null, ct,
                        allowNotFound: true).ConfigureAwait(false);
                    if ((await FindDomainAsync(workerName, hostname, ct).ConfigureAwait(false)).ValueKind != JsonValueKind.Undefined)
                        throw new InvalidOperationException("The Dashboard domain is still attached. Retry destroy after the change propagates.");
                }
            }
            // Do not force deletion through an outstanding binding from another Worker.
            await client.SendAsync(HttpMethod.Delete, Script(workerName), null, ct, allowNotFound: true).ConfigureAwait(false);
            await WaitForWorkerAsync(workerName, present: false, ct).ConfigureAwait(false);
        }
        logger.LogInformation("Removed Dashboard Worker {Worker}.", workerName);
    }

    private async Task<string?> CheckConfigAsync(string name, string directory, bool hasContainer, CancellationToken ct)
    {
        var path = Path.Combine(directory, "wrangler.jsonc");
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var config = document.RootElement;
        if (Text(config, "name") != name || !config.TryGetProperty("vars", out var variables) || Text(variables, Owner) != name ||
            !config.TryGetProperty("preview_urls", out var previews) || previews.ValueKind != JsonValueKind.False ||
            !config.TryGetProperty("workers_dev", out var workersDev) || workersDev.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            config.TryGetProperty("route", out _) ||
            (config.TryGetProperty("routes", out var routes) && routes.GetArrayLength() != 0) ||
            config.TryGetProperty("containers", out var containers) != hasContainer ||
            (hasContainer && (containers.GetArrayLength() != 1 || Text(containers[0], "name") != name ||
                Text(containers[0], "class_name") != "DashboardContainer")))
        {
            throw new InvalidOperationException($"Dashboard Worker configuration for '{name}' does not match this deployment. Regenerate the publish output.");
        }
        var hostname = Text(variables, hasContainer ? "DASHBOARD_HOST" : "OTLP_HOST");
        var plan = context.Environment?.Dashboard;
        if (hostname is null || Uri.CheckHostName(hostname) != UriHostNameType.Dns ||
            workersDev.GetBoolean() != IsWorkersDev(hostname) ||
            (plan is not null && hostname != (hasContainer ? plan.BrowserEndpoint : plan.IngestionEndpoint).Host))
            throw new InvalidOperationException("The Dashboard Worker hostname does not match this deployment.");
        if (workersDev.GetBoolean()) return null;
        await CheckDomainAsync(name, hostname, ct).ConfigureAwait(false);
        return hostname;
    }

    private async Task ConfigureRoutesAsync(string name, string? hostname, CancellationToken ct)
    {
        var subdomain = await client.SendAsync(HttpMethod.Get, $"{Script(name)}/subdomain", null, ct).ConfigureAwait(false);
        if (!subdomain.TryGetProperty("enabled", out var enabled) || enabled.GetBoolean() != (hostname is null) ||
            !subdomain.TryGetProperty("previews_enabled", out var previews) || previews.ValueKind != JsonValueKind.False)
            throw new InvalidOperationException("Could not verify the Dashboard workers.dev and preview URL settings.");
        if (hostname is null) return;

        // Wrangler's publishCustomDomains turns both override flags on without a TTY.
        // Use its records API directly so a DNS or Worker conflict can never be overwritten.
        await client.SendAsync(HttpMethod.Put, $"{Script(name)}/domains/records", new
        {
            override_scope = false,
            override_existing_origin = false,
            override_existing_dns_record = false,
            origins = new[] { new { hostname, enabled = true, previews_enabled = false } }
        }, ct).ConfigureAwait(false);
        var domain = await FindDomainAsync(name, hostname, ct).ConfigureAwait(false);
        if (domain.ValueKind == JsonValueKind.Undefined ||
            !domain.TryGetProperty("enabled", out var active) || active.ValueKind != JsonValueKind.True ||
            !domain.TryGetProperty("previews_enabled", out var preview) || preview.ValueKind != JsonValueKind.False)
            throw new InvalidOperationException("Could not verify the secured Dashboard custom domain. Check DNS and preview settings and retry.");
    }

    private static bool IsWorkersDev(string host) => host.EndsWith(".workers.dev", StringComparison.OrdinalIgnoreCase);

    private static string? PublicHost(string name, JsonElement bindings)
    {
        var variable = name.EndsWith("-otlp", StringComparison.Ordinal) ? "OTLP_HOST" : "DASHBOARD_HOST";
        return Text(bindings.EnumerateArray().SingleOrDefault(b => Text(b, "type") == "plain_text" &&
            Text(b, "name") == variable), "text");
    }

    public async Task CheckDomainAsync(string workerName, string hostname, CancellationToken ct)
        => _ = await FindDomainAsync(workerName, hostname, ct).ConfigureAwait(false);

    private async Task<JsonElement> FindDomainAsync(string workerName, string hostname, CancellationToken ct)
    {
        if (Uri.CheckHostName(hostname) != UriHostNameType.Dns)
        {
            throw new ArgumentException("Use an exact Dashboard DNS hostname.", nameof(hostname));
        }
        var domains = await client.SendAsync(HttpMethod.Get,
            $"{Account}/workers/domains?hostname={Uri.EscapeDataString(hostname)}", null, ct).ConfigureAwait(false);
        var domain = domains.EnumerateArray().SingleOrDefault(d => string.Equals(Text(d, "hostname"), hostname, StringComparison.OrdinalIgnoreCase));
        if (domain.ValueKind != JsonValueKind.Undefined && Text(domain, "service") != workerName)
            throw new InvalidOperationException($"Dashboard hostname '{hostname}' is already assigned to a different Worker.");
        return domain;
    }

    private async Task<JsonElement> ReadOwnedWorkerAsync(string name, CancellationToken ct)
    {
        if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant))
        {
            throw new ArgumentException("Invalid Dashboard Worker name.", nameof(name));
        }
        var settings = await client.SendAsync(HttpMethod.Get, $"{Script(name)}/settings", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (settings.ValueKind == JsonValueKind.Undefined)
        {
            return default;
        }
        if (!settings.TryGetProperty("bindings", out var bindings) || bindings.ValueKind != JsonValueKind.Array ||
            !bindings.EnumerateArray().Any(binding => Text(binding, "name") == Owner &&
                Text(binding, "type") == "plain_text" && Text(binding, "text") == name))
        {
            throw new InvalidOperationException($"Refusing to modify Worker '{name}'. Its Dashboard ownership marker is absent or differs.");
        }
        if (context.Environment?.DashboardOptions is { } options && PublicHost(name, bindings) is { } host)
        {
            var requested = name.EndsWith("-otlp", StringComparison.Ordinal) ? options.IngestionDomain : options.Domain;
            if (requested is null ? !IsWorkersDev(host) : requested != host)
                throw new InvalidOperationException("The deployed Dashboard hostname has changed. Destroy the original deployment using its previous domain before changing it.");
        }
        return bindings;
    }

    private async Task<JsonElement> ReadOwnedContainerAsync(string name, JsonElement bindings, CancellationToken ct)
    {
        var applications = await client.SendAsync(HttpMethod.Get, $"{Account}/containers/applications?name={name}", null, ct).ConfigureAwait(false);
        var application = applications.EnumerateArray().SingleOrDefault(a => Text(a, "name") == name);
        if (application.ValueKind == JsonValueKind.Undefined)
        {
            return default;
        }
        var doBinding = bindings.ValueKind == JsonValueKind.Array
            ? bindings.EnumerateArray().SingleOrDefault(b => Text(b, "type") == "durable_object_namespace"
                && Text(b, "name") == "DASHBOARD" && Text(b, "class_name") == "DashboardContainer"
                && (Text(b, "script_name") is null || Text(b, "script_name") == name)) : default;
        var id = Text(doBinding, "namespace_id");
        if (doBinding.ValueKind != JsonValueKind.Undefined && string.IsNullOrEmpty(id))
        {
            // Some versions of the script settings API omit the namespace ID.
            var namespaces = await client.SendAsync(HttpMethod.Get, $"{Account}/workers/durable_objects/namespaces?per_page=1000", null, ct).ConfigureAwait(false);
            id = Text(namespaces.EnumerateArray().SingleOrDefault(n => Text(n, "script") == name &&
                Text(n, "class") == "DashboardContainer"), "id");
        }
        if (string.IsNullOrEmpty(id) || !application.TryGetProperty("durable_objects", out var linked) || Text(linked, "namespace_id") != id)
        {
            throw new InvalidOperationException($"Container '{name}' is not bound to this Dashboard's Durable Object.");
        }
        return application;
    }

    private async Task<JsonElement> WaitForWorkerAsync(string name, bool present, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var bindings = await ReadOwnedWorkerAsync(name, ct).ConfigureAwait(false);
            if ((bindings.ValueKind != JsonValueKind.Undefined) == present)
            {
                return bindings;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"Could not verify Dashboard Worker '{name}' after the change. Retry to reconcile.");
    }

    private async Task WaitForContainerAsync(string name, JsonElement bindings, bool present, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var app = await ReadOwnedContainerAsync(name, bindings, ct).ConfigureAwait(false);
            if ((app.ValueKind != JsonValueKind.Undefined) == present)
            {
                if (present && Text(app, "active_rollout_id") is { Length: > 0 } rollout)
                {
                    await WaitForRolloutAsync(Text(app, "id"), rollout, ct).ConfigureAwait(false);
                }
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"Could not verify Dashboard container '{name}' after the change. Retry to reconcile.");
    }

    // Wrangler can return before the scheduler has finished upgrading the running
    // application. A reverted or superseded rollout must not be reported as success.
    private async Task WaitForRolloutAsync(string? application, string rollout, CancellationToken ct)
    {
        if (!Guid.TryParse(application, out _) || !Guid.TryParse(rollout, out _))
        {
            throw new InvalidOperationException("Cloudflare returned an invalid Dashboard rollout identifier.");
        }
        var path = $"{Account}/containers/applications/{application}/rollouts/{rollout}";
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var response = await client.SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
            switch (Text(response, "status"))
            {
                case "completed":
                    return;
                case "pending":
                case "progressing":
                    await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                    break;
                case "reverted":
                case "replaced":
                    throw new InvalidOperationException("The Dashboard rollout was reverted or replaced. Inspect its container events before retrying.");
                default:
                    throw new InvalidOperationException("Cloudflare returned an unknown Dashboard rollout status.");
            }
        }
        throw new TimeoutException("The Dashboard rollout has not completed. Check its status in Cloudflare before retrying.");
    }

    private static bool HasBinding(JsonElement bindings, string name, string type) =>
        bindings.ValueKind == JsonValueKind.Array && bindings.EnumerateArray().Any(b => Text(b, "type") == type && Text(b, "name") == name);

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
}
