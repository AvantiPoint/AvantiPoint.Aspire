namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using System.Text.Json;
using System.Text.RegularExpressions;
using Model;

internal sealed class ResourceDiscovery(CloudflareReadClient api, LiveSettings settings)
{
    // Each refresh or command gets its own discovery session. Share account and script
    // lookups within a poll, never across a redeploy or a command authorization check.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<JsonElement>>> _subdomains = new();

    private Task<JsonElement> SubdomainAsync(string path, CancellationToken ct) =>
        _subdomains.GetOrAdd(path, key => new Lazy<Task<JsonElement>>(() => api.ReadAsync(key, ct))).Value;

    public async Task<ResourceSnapshot> InspectAsync(DashboardResource resource, CancellationToken ct)
    {
        var properties = new Dictionary<string, string>();
        foreach (var (key, value) in resource.Properties)
        {
            if (key is "service.name" or "provider" or "containerApplication" or "className" or "port" or "maxInstances")
                properties[key] = Redaction.Scrub(value, settings);
        }
        var internalEndpoints = Origins(resource.InternalEndpoints);
        var endpoints = Origins(resource.Endpoints);
        foreach (var (key, value) in internalEndpoints)
            endpoints[key] = value;
        var snapshot = new ResourceSnapshot(resource.Name, resource.Type)
        {
            WorkerScriptName = resource.Type == "Worker" ? resource.CloudflareId : null,
            Parent = resource.Parent,
            Dependencies = resource.References,
            Endpoints = endpoints,
            InternalEndpoints = internalEndpoints.Keys.ToHashSet(),
            Properties = properties,
            Environment = resource.EnvironmentVariableNames.Distinct().ToDictionary(k => k, _ => "[redacted]")
        };

        var id = resource.CloudflareId;
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || string.IsNullOrWhiteSpace(settings.ReadToken))
            return snapshot;
        var escaped = Uri.EscapeDataString(id);
        var found = default(JsonElement);
        switch (resource.Type)
        {
            case "Container" when resource.Properties.TryGetValue("containerApplication", out var app):
                found = await MatchAsync($"containers/applications?name={Uri.EscapeDataString(app)}", "name", app, ct);
                var status = found.Field("health");
                var instances = status.Field("instances");
                var active = instances.Field("active");
                AddNumber(properties, "activeInstances", active);
                AddNumber(properties, "assignedInstances", instances.Field("assigned"));
                AddNumber(properties, "startingInstances", instances.Field("starting"));
                var health = status.Text("summary") switch
                {
                    "healthy" => "Healthy",
                    "unhealthy" => "Unhealthy",
                    "degraded" => "Degraded",
                    _ => null
                };
                // Zero active instances can mean a cold or idle container. Do not report a failure.
                snapshot = snapshot with
                {
                    Health = health,
                    State = active.ValueKind == JsonValueKind.Number && active.TryGetInt32(out var count) && count > 0
                        ? found.Text("scheduling_policy") == "durable_object" ? "Active" : "Running"
                        : null
                };
                if (found.ValueKind == JsonValueKind.Object && settings.CommandToken is not null &&
                    await RestartOriginAsync(resource, ct) is not null)
                    snapshot = snapshot with { Commands = ["restart"] };
                break;
            case "Worker":
                var result = await api.ReadAsync($"workers/scripts/{escaped}/deployments", ct);
                var deployments = result.Field("deployments");
                if (deployments.ValueKind == JsonValueKind.Array && deployments.GetArrayLength() > 0)
                {
                    found = deployments[0];
                    if (found.Text("created_on") is string timestamp && DateTimeOffset.TryParse(timestamp, out var created))
                        properties["activeDeployment"] = created.ToString("O");
                }
                break;
            case "Pages":
                found = await api.ReadAsync($"pages/projects/{escaped}", ct);
                if (found.Text("name") != id)
                    found = default;
                if (found.Text("subdomain") is string host &&
                    Regex.IsMatch(host, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.pages\.dev\z"))
                    AddOrigin(endpoints, "pages.dev", $"https://{host}");
                var stage = found.Field("latest_deployment").Field("latest_stage").Text("status");
                if (stage is "success" or "failure" or "active" or "canceled" or "skipped" or "idle")
                    properties["latestDeployment"] = stage;
                break;
            case "R2":
                found = await api.ReadAsync($"r2/buckets/{escaped}", ct);
                if (found.Text("name") != id)
                    found = default;
                break;
            case "D1":
                found = await MatchAsync($"d1/database?name={escaped}", "name", id, ct);
                AddNumber(properties, "bytes", found.Field("file_size"));
                break;
            case "KV":
                found = await MatchAsync("storage/kv/namespaces?per_page=100", "title", id, ct, pages: 10);
                break;
            case "Queue":
                found = await MatchAsync($"queues?name={escaped}", "queue_name", id, ct);
                AddNumber(properties, "consumers", found.Field("consumers_total_count"));
                break;
            case "Vectorize":
                found = await api.ReadAsync($"vectorize/v2/indexes/{escaped}", ct);
                if (found.Text("name") != id)
                    found = default;
                AddNumber(properties, "dimensions", found.Field("config").Field("dimensions"));
                break;
            case "Hyperdrive":
                found = await MatchAsync("hyperdrive/configs", "name", id, ct);
                break;
            case "AIGateway":
                found = await api.ReadAsync($"ai-gateway/gateways/{escaped}", ct);
                if (found.Text("id") != id)
                    found = default;
                break;
            default:
                // The logical Cloudflare environment and Workers AI do not have a
                // standalone running process whose lifecycle could be inferred here.
                return snapshot;
        }
        if (found.ValueKind != JsonValueKind.Object)
            return snapshot;
        if (resource.Type is "Worker" or "Container" && await WorkerOriginAsync(id, ct) is string origin)
            AddOrigin(endpoints, "workers.dev", origin);
        properties["deployment"] = "Provisioned";
        return snapshot with { State = snapshot.State ?? "Provisioned" };
    }

    private async Task<JsonElement> MatchAsync(string route, string key, string id, CancellationToken ct, int pages = 1)
    {
        for (var page = 1; page <= pages; page++)
        {
            var values = await api.ReadAsync(pages == 1 ? route : $"{route}&page={page}", ct);
            if (values.ValueKind != JsonValueKind.Array)
                break;
            foreach (var item in values.EnumerateArray())
            {
                if (item.Text(key) == id)
                    return item;
            }
            if (values.GetArrayLength() < 100)
                break;
        }
        return default;
    }

    // A management request can go only to a provider-confirmed hostname of this
    // exact deployment. Never follow a redirect or use an endpoint supplied by RPC.
    public async Task<Uri?> RestartOriginAsync(DashboardResource resource, CancellationToken ct)
    {
        if (resource.Type != "Container" || !resource.Properties.TryGetValue("allowsRestart", out var allowed) ||
            allowed != "true" || resource.CloudflareId is not string worker ||
            !Regex.IsMatch(worker, @"\A[a-zA-Z0-9_-]{1,63}\z"))
            return null;
        if (resource.Endpoints.Count != 0)
        {
            var domains = await api.ReadAsync($"workers/domains?service={worker}", ct);
            if (domains.ValueKind == JsonValueKind.Array)
            {
                var origins = Origins(resource.Endpoints);
                foreach (var domain in domains.EnumerateArray())
                {
                    if (domain.Text("service") == worker && domain.Text("hostname") is string host &&
                        Uri.CheckHostName(host) == UriHostNameType.Dns && host.Contains('.') &&
                        origins.Values.Contains($"https://{host}", StringComparer.OrdinalIgnoreCase))
                        return new Uri($"https://{host}/_aspire/restart");
                }
            }
        }
        return await WorkerOriginAsync(worker, ct) is string origin
            ? new Uri($"{origin}/_aspire/restart") : null;
    }

    private static void AddOrigin(Dictionary<string, string> endpoints, string key, string origin)
    {
        if (!endpoints.Values.Contains(origin, StringComparer.OrdinalIgnoreCase))
            endpoints.TryAdd(key, origin);
    }

    private async Task<string?> WorkerOriginAsync(string worker, CancellationToken ct)
    {
        const string label = @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z";
        if (!Regex.IsMatch(worker, label))
            return null;
        var script = await SubdomainAsync($"workers/scripts/{worker}/subdomain", ct);
        if (script.Field("enabled").ValueKind != JsonValueKind.True)
            return null;
        var account = await SubdomainAsync("workers/subdomain", ct);
        return account.Text("subdomain") is string zone && Regex.IsMatch(zone, label)
            ? $"https://{worker}.{zone}.workers.dev" : null;
    }

    private static Dictionary<string, string> Origins(Dictionary<string, string> endpoints) =>
        endpoints.Where(e => Uri.TryCreate(e.Value, UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.HostNameType == UriHostNameType.Dns)
            .ToDictionary(e => e.Key, e => new Uri(e.Value).GetLeftPart(UriPartial.Authority));

    private static void AddNumber(Dictionary<string, string> properties, string key, JsonElement field)
    {
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out long n))
            properties[key] = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
