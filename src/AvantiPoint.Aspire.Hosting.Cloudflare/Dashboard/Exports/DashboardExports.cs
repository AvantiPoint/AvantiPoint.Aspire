using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Exports;

/// <summary>
/// Cloudflare exports Worker telemetry as OTLP/HTTP JSON. Each signal needs its own
/// account destination. Keep the authorization header in the control plane only.
/// </summary>
internal sealed class DashboardExports(DashboardApiClient api, HttpClient receiver)
{
    private static readonly string[] Signals = ["logs", "traces"];

    public Task EnsureAsync(DashboardDeployment deployment, CancellationToken cancellationToken)
    {
        if (!deployment.TelemetryEnabled || !deployment.ExportWorkerTelemetry)
            return Task.CompletedTask;

        return ReconcileAsync(deployment, remove: false, cancellationToken);
    }

    public Task DeleteAsync(DashboardDeployment deployment, CancellationToken cancellationToken)
        => ReconcileAsync(deployment, remove: true, cancellationToken);

    private async Task ReconcileAsync(DashboardDeployment deployment, bool remove, CancellationToken ct)
    {
        var workers = deployment.WorkerNames
            .Where(name => !name.Equals(deployment.WorkerName, StringComparison.OrdinalIgnoreCase)
                && !name.Equals(deployment.IngestionWorkerName, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (!remove && workers.Length == 0)
            return;
        if (deployment.IngestionEndpoint is not { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 })
            throw new InvalidOperationException("Worker exports require a secure Dashboard ingestion URL.");

        var wanted = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var name in workers)
        {
            if (!Regex.IsMatch(name, @"\A[a-z0-9_][a-z0-9_-]*\z", RegexOptions.CultureInvariant))
                throw new InvalidOperationException("Invalid Worker name for telemetry export.");
            wanted[name] = remove ? [] : GetSignals(deployment, name);
        }

        var path = $"accounts/{deployment.AccountId}/workers/observability/destinations";
        var prefix = "avp-" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{deployment.AccountId}/{deployment.WorkerName}")))[..24];
        var destinations = await FindOwnedAsync(path, prefix, deployment.IngestionEndpoint, workers, ct).ConfigureAwait(false);
        foreach (var signal in Signals)
        {
            if (!wanted.Values.Any(signals => signals.Contains(signal)))
                continue;

            if (string.IsNullOrWhiteSpace(deployment.TelemetryToken))
                throw new InvalidOperationException("A Dashboard ingestion credential is required to configure Worker exports.");

            var name = $"{prefix}-{signal}";
            var url = new Uri(deployment.IngestionEndpoint, $"/v1/{signal}").AbsoluteUri;
            var headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {deployment.TelemetryToken}" };
            await VerifyReceiverAsync(url, signal, deployment.TelemetryToken, ct).ConfigureAwait(false);
            if (destinations.TryGetValue(signal, out var slug))
            {
                // The API masks existing headers. Replace rather than compare them, so
                // rotating the Dashboard key updates the destination without recreating it.
                await api.SendAsync(HttpMethod.Patch, $"{path}/{slug}", new
                {
                    enabled = true,
                    configuration = new { type = "logpush", url, headers, replaceHeaders = true },
                }, ct).ConfigureAwait(false);
            }
            else
            {
                // The publisher just verified both anonymous denial and authenticated delivery.
                // Avoid a second, control-plane probe against a freshly deployed Worker.
                await api.SendAsync(HttpMethod.Post, path, new
                {
                    name,
                    skipPreflightCheck = true,
                    enabled = true,
                    configuration = new { type = "logpush", url, headers, logpushDataset = $"opentelemetry-{signal}" },
                }, ct).ConfigureAwait(false);
            }
        }

        // Apply settings after Wrangler has uploaded the application Worker. This also
        // avoids embedding any deployment credentials in user-authored Wrangler files.
        foreach (var (worker, signals) in wanted)
        {
            if (signals.Count > 0 || destinations.Count > 0)
                await UpdateWorkerAsync(deployment.AccountId, worker, prefix, signals, destinations, remove, ct).ConfigureAwait(false);
        }

        foreach (var (signal, slug) in destinations)
        {
            if (!wanted.Values.Any(signals => signals.Contains(signal)))
                await api.SendAsync(HttpMethod.Delete, $"{path}/{slug}", null, ct, allowNotFound: true).ConfigureAwait(false);
        }
    }

    private async Task VerifyReceiverAsync(string url, string signal, string token, CancellationToken ct)
    {
        // Use the redirect-disabled client without the Cloudflare management authorization.
        // Passing an anonymous challenge first avoids sending credentials to an unready route.
        var payload = signal == "logs" ? """{"resourceLogs":[]}""" : """{"resourceSpans":[]}""";
        foreach (var authenticated in new[] { false, true })
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                if (authenticated)
                    request.Headers.Authorization = new("Bearer", token);
                try
                {
                    using var response = await receiver.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    if (!authenticated && status == 401)
                        break;
                    if (authenticated && status == 200 && response.Content.Headers.ContentType?.MediaType == "application/json")
                    {
                        await response.Content.LoadIntoBufferAsync(1024, ct).ConfigureAwait(false);
                        if ((await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim() == "{}")
                            break;
                    }
                    if (attempt >= 5 || status is not (404 or 429 or >= 500))
                        throw new InvalidOperationException($"Dashboard OTLP {signal} preflight failed (HTTP {status}). Check routing and the ingestion key.");
                }
                catch (HttpRequestException) when (attempt < 5) { }
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<Dictionary<string, string>> FindOwnedAsync(
        string path, string prefix, Uri endpoint, string[] workers, CancellationToken ct)
    {
        var owned = new Dictionary<string, string>(StringComparer.Ordinal);
        // This endpoint uses perPage, not the per_page used by many Cloudflare APIs.
        for (var page = 1; ; page++)
        {
            var results = await api.SendAsync(HttpMethod.Get,
                $"{path}?page={page}&perPage=50&orderBy=created&order=asc", null, ct).ConfigureAwait(false);
            foreach (var item in results.EnumerateArray())
            {
                var name = item.GetProperty("name").GetString();
                var signal = Array.Find(Signals, signal => name == $"{prefix}-{signal}");
                if (signal is null)
                    continue;
                var config = item.GetProperty("configuration");
                var slug = item.GetProperty("slug").GetString();
                if (string.IsNullOrEmpty(slug) || !Regex.IsMatch(slug, @"\A[a-zA-Z0-9_-]+\z", RegexOptions.CultureInvariant)
                    || !owned.TryAdd(signal, slug)
                    || config.GetProperty("type").GetString() != "logpush"
                    || config.GetProperty("logpushDataset").GetString() != $"opentelemetry-{signal}"
                    || config.GetProperty("url").GetString() != new Uri(endpoint, $"/v1/{signal}").AbsoluteUri
                    || item.GetProperty("scripts").EnumerateArray().Any(s => !workers.Contains(s.GetString(), StringComparer.Ordinal)))
                {
                    throw new InvalidOperationException($"Cannot establish exclusive ownership of Cloudflare destination '{name}'. Check its endpoint and attached Workers.");
                }
            }
            if (results.GetArrayLength() < 50)
                return owned;
        }
    }

    private static HashSet<string> GetSignals(DashboardDeployment deployment, string name)
    {
        if (!deployment.WorkerDirectories.TryGetValue(name, out var directory))
            return [.. Signals]; // Generated application container shim.

        var config = WorkerScriptName.LoadConfiguration(directory);
        if (config?["name"]?.GetValue<string>() != name ||
            config["account_id"]?.GetValue<string>() is { } account && account != deployment.AccountId)
            throw new InvalidOperationException("Cannot match the Worker to its Wrangler configuration for telemetry export.");

        // Live settings contain platform defaults (including enabled=false), so
        // inspect the source configuration to distinguish an explicit opt-out.
        var options = config["observability"];
        return Signals.Where(signal =>
            options?[signal]?["enabled"]?.GetValue<bool>() ?? options?["enabled"]?.GetValue<bool>() ?? true)
            .ToHashSet(StringComparer.Ordinal);
    }

    private async Task UpdateWorkerAsync(string account, string worker, string prefix,
        HashSet<string> wanted, Dictionary<string, string> existing, bool remove, CancellationToken ct)
    {
        var path = $"accounts/{account}/workers/workers/{worker}";
        var result = await api.SendAsync(HttpMethod.Get, path, null, ct, allowNotFound: remove).ConfigureAwait(false);
        if (remove && result.ValueKind == JsonValueKind.Undefined)
            return;
        if (result.GetProperty("name").GetString() != worker)
            throw new InvalidOperationException("Cloudflare returned a different Worker when configuring observability.");

        var settings = JsonSerializer.Deserialize<JsonObject>(result.GetProperty("observability")) ?? new JsonObject();
        var changed = false;
        foreach (var signal in Signals)
        {
            var destination = $"{prefix}-{signal}";
            var options = settings[signal]?.AsObject();
            var names = options?["destinations"]?.AsArray();
            if (!wanted.Contains(signal))
            {
                if (existing.ContainsKey(signal) && names is not null)
                {
                    for (var i = names.Count - 1; i >= 0; i--)
                    {
                        if (names[i]?.GetValue<string>() == destination)
                        {
                            names.RemoveAt(i);
                            changed = true;
                        }
                    }
                }
                continue;
            }

            options ??= (settings[signal] = new JsonObject()).AsObject();
            names ??= (options["destinations"] = new JsonArray()).AsArray();
            if (options["enabled"]?.GetValue<bool>() != true)
            {
                options["enabled"] = true;
                changed = true;
            }
            if (!names.Any(item => item?.GetValue<string>() == destination))
            {
                names.Add(destination);
                changed = true;
            }
        }

        if (!changed)
            return;

        // PATCH Worker requires the following sibling fields. Preserve their values
        // exactly and never copy preview environment bindings or other metadata.
        await api.SendAsync(HttpMethod.Patch, path, new
        {
            name = worker,
            logpush = result.GetProperty("logpush"),
            subdomain = result.GetProperty("subdomain"),
            tags = result.GetProperty("tags"),
            tail_consumers = result.GetProperty("tail_consumers"),
            observability = settings,
        }, ct).ConfigureAwait(false);
    }
}
