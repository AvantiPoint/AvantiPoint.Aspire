namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using Model;

// Observe only the public endpoint of an enrolled Container App. No Azure
// management credential or Cloudflare API request is needed for this check.
internal static class AzureContainerAppProbe
{
    public static async Task<ResourceSnapshot> InspectAsync(HttpClient http, LiveSettings settings,
        DashboardResource resource, CancellationToken ct)
    {
        var properties = new Dictionary<string, string> { ["provider"] = "Azure Container Apps" };
        var endpoints = new Dictionary<string, string>();
        var snapshot = new ResourceSnapshot(resource.Name, resource.Type)
        {
            Parent = resource.Parent,
            Dependencies = resource.References,
            Properties = properties,
            Endpoints = endpoints,
            Environment = resource.EnvironmentVariableNames.Distinct().ToDictionary(key => key, _ => "[redacted]")
        };
        if (resource.Type != "AzureContainerApp")
            return snapshot;

        properties["service.name"] = resource.Name;
        if (!resource.Endpoints.TryGetValue("https", out var origin) ||
            !AzureContainerAppEndpoint.TryGetOrigin(origin, out var uri) ||
            Redaction.ContainsCredential(origin, settings))
            return snapshot;

        endpoints["https"] = uri.GetLeftPart(UriPartial.Authority);
        // LiveResources=false omits the read token. Neither the token nor
        // the probe path is sent to the Dashboard.
        if (string.IsNullOrWhiteSpace(settings.ReadToken) ||
            !resource.Properties.TryGetValue("health.path", out var path) ||
            !AzureContainerAppEndpoint.IsHealthPath(path) || Redaction.ContainsCredential(path, settings))
            return snapshot;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            // LiveServiceExtensions disables redirects and cookies. Credentials
            // on Cloudflare requests are per message, never client defaults.
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, path));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            // The HTTP result says nothing about replica counts or lifecycle.
            return snapshot with
            {
                State = $"HTTP {status}",
                Health = status switch
                {
                    >= 200 and < 300 => "Healthy",
                    >= 500 and < 600 => "Unhealthy",
                    _ => null
                }
            };
        }
        catch (HttpRequestException) { return snapshot; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return snapshot; }
    }
}
