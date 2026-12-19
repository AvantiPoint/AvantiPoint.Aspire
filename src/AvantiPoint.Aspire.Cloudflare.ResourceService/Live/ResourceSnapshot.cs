namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

public sealed record ResourceSnapshot(string Name, string Type)
{
    public string DisplayName { get; init; } = Name;
    // Public Wrangler identity from the deployment inventory, separate from scrubbed display values.
    internal string? WorkerScriptName { get; init; }
    public string? Parent { get; init; }
    public string? State { get; init; }
    public string? Health { get; init; }
    public IReadOnlyList<string> Dependencies { get; init; } = [];
    public IReadOnlyList<string> Commands { get; init; } = [];
    public IReadOnlyDictionary<string, string> Endpoints { get; init; } = new Dictionary<string, string>();
    public IReadOnlySet<string> InternalEndpoints { get; init; } = new HashSet<string>();
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
}
