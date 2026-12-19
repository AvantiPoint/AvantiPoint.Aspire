using Aspire.DashboardService.Proto.V1;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using Value = Google.Protobuf.WellKnownTypes.Value;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService;

internal sealed class DashboardResourceMapper(ResourceServerOptions options)
{
    // The Dashboard requires CreatedAt even for resources with no provider timestamps.
    // This is when the service's inventory was created, never a container start time.
    private readonly DateTimeOffset _inventoryCreatedAt = DateTimeOffset.UtcNow;

    internal bool CanRestart(ResourceSnapshot snapshot) => options.AllowRestart && snapshot.Type == "Container" &&
        snapshot.Commands.Contains("restart", StringComparer.Ordinal);

    internal string Scrub(string value) => options.ContainsCredential(value) ? "[redacted]" : Redaction.Scrub(value);

    // Aspire joins resource.Name to the OTLP composite name. The application
    // Worker supplies service.name without a replica suffix. Native Workers
    // instead emit the deployed script name, which can differ from the AppHost
    // identity used for relationships, commands and live data lookups.
    internal string GetName(ResourceSnapshot snapshot) =>
        snapshot.Type == "Worker" &&
        snapshot.WorkerScriptName is { Length: > 0 and <= 253 } name &&
        name[0] != '-' && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_') &&
        !options.ContainsCredential(name) ? name : snapshot.Name;

    internal Resource Map(ResourceSnapshot snapshot, IReadOnlyDictionary<string, string> names)
    {
        var result = new Resource
        {
            Name = names[snapshot.Name],
            CreatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(_inventoryCreatedAt),
            ResourceType = snapshot.Type,
            DisplayName = snapshot.DisplayName,
            Uid = $"{options.Application}/{options.Environment}/{snapshot.Name}",
        };
        AddProperty("resource.name", result.Name);
        AddProperty("resource.uid", result.Uid);
        AddProperty("resource.displayName", result.DisplayName);
        AddProperty("resource.type", result.ResourceType);

        if (snapshot.State is { Length: > 0 } state)
        {
            result.State = Scrub(state);
            AddProperty("resource.state", result.State);
        }
        if (snapshot.Health is "Healthy" or "Unhealthy" or "Degraded")
        {
            result.HealthReports.Add(new HealthReport
            {
                Key = snapshot.Type == "AzureContainerApp" ? "HTTPS probe" : "Cloudflare",
                Status = Enum.Parse<HealthStatus>(snapshot.Health),
            });
            result.StateStyle = snapshot.Health switch
            {
                "Healthy" => "success",
                "Degraded" => "warning",
                _ => "error",
            };
            AddProperty("resource.healthState", snapshot.Health);
        }

        if (snapshot.Parent is { Length: > 0 } parent)
        {
            AddProperty("resource.parentName", names.GetValueOrDefault(parent, parent));
            result.Relationships.Add(new ResourceRelationship { ResourceName = parent, Type = "Parent" });
        }
        foreach (var reference in snapshot.Dependencies.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            result.Relationships.Add(new ResourceRelationship { ResourceName = reference, Type = "Reference" });

        // Aspire's sensitive property flag permits revealing a value. Never transmit
        // environment values, connection strings, or provider credentials to the UI.
        foreach (var name in snapshot.Environment.Keys.Order(StringComparer.Ordinal))
            result.Environment.Add(new EnvironmentVariable { Name = name, IsFromSpec = true });
        foreach (var (key, value) in snapshot.Properties.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // A valid public script name can match the heuristic for opaque secrets.
            // Only reuse the validated identity already exposed as the resource name.
            if (key == "service.name" && snapshot.Type is "Worker" or "AzureContainerApp")
            {
                AddProperty(key, result.Name, highlighted: true);
                continue;
            }
            if (!key.StartsWith("resource.", StringComparison.OrdinalIgnoreCase) && !SensitiveName(key))
                AddProperty(key, Scrub(value), highlighted: true);
        }
        foreach (var (name, endpoint) in snapshot.Endpoints.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || options.ContainsCredential(endpoint))
                continue;
            result.Urls.Add(new Url
            {
                EndpointName = name,
                DisplayProperties = new() { DisplayName = name },
                FullUrl = uri.GetLeftPart(UriPartial.Authority) + "/",
                IsInternal = snapshot.InternalEndpoints.Contains(name),
            });
        }
        if (CanRestart(snapshot))
        {
            result.Commands.Add(new ResourceCommand
            {
                Name = "restart",
                DisplayName = "Restart",
                ConfirmationMessage = $"Restart {result.DisplayName} in {options.Environment}?",
                IconName = "ArrowClockwise",
                State = ResourceCommandState.Enabled,
            });
        }

        return result;

        void AddProperty(string key, string value, bool highlighted = false) =>
            result.Properties.Add(new ResourceProperty { Name = key, Value = Value.ForString(value), IsHighlighted = highlighted });
    }

    private static bool SensitiveName(string key)
    {
        var normalized = string.Concat(key.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        return normalized.Contains("password") || normalized.Contains("token") || normalized.Contains("credential")
            || normalized.Contains("secret") || normalized.Contains("connectionstring") || normalized.Contains("apikey")
            || normalized.Contains("privatekey") || normalized.Contains("accesskey") || normalized.Contains("authorization");
    }
}
