namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Model;

/// <summary>Allowlisted resource metadata. Live state and runtime credentials never belong in the deployment inventory.</summary>
internal sealed record DashboardResource
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string? CloudflareId { get; init; }
    public string? Parent { get; init; }
    public string[] References { get; init; } = [];
    public Dictionary<string, string> Endpoints { get; init; } = [];
    public Dictionary<string, string> InternalEndpoints { get; init; } = [];
    public Dictionary<string, string> Properties { get; init; } = [];
    public string[] EnvironmentVariableNames { get; init; } = [];
}
