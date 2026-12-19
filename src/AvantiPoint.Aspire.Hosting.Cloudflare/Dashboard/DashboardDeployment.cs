namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;

// A runtime object, never a serializable manifest or record with generated ToString.
internal sealed class DashboardDeployment
{
    public string WorkerName { get; init; } = "";
    public string IngestionWorkerName => WorkerName + "-otlp";
    public string AccountId { get; init; } = "";
    public string ApplicationName { get; init; } = "";
    public string EnvironmentName { get; init; } = "";
    public Uri IngestionEndpoint { get; init; } = null!;
    public Uri BrowserEndpoint { get; init; } = null!;
    public string Directory { get; init; } = "";
    internal AvantiPoint.Aspire.Cloudflare.ResourceService.Model.DashboardInventory? SharedInventory { get; set; }
    public string IngestionDirectory => Path.Combine(Directory, "ingestion");
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TelemetryToken { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CommandToken { get; set; }
    public bool AllowRestart { get; init; }
    public bool TelemetryEnabled { get; init; }
    public bool AutomaticTelemetry { get; init; }
    public bool OverrideTelemetry { get; init; }
    public bool ExportWorkerTelemetry { get; init; }
    public IReadOnlyList<string> WorkerNames { get; init; } = [];
    public IReadOnlyDictionary<string, string> WorkerDirectories { get; init; } = new Dictionary<string, string>();
}
