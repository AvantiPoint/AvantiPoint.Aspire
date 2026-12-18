using Aspire.Hosting;

namespace AvantiPoint.Aspire.Hosting.Cloudflare;

/// <summary>Cloudflare deployment settings. Credentials are resolved separately at deployment time.</summary>
[AspireExport(ExposeProperties = true)]
public sealed class CloudflareDashboardOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Stable application identity. Defaults to the AppHost's application name.</summary>
    public string? ApplicationName { get; set; }
    /// <summary>Isolation boundary within the application. Defaults to the Cloudflare resource name.</summary>
    public string? EnvironmentName { get; set; }
    /// <summary>An exact release, latest-stable, or null to follow the AppHost servicing line.</summary>
    public string? Version { get; set; }
    public string? Domain { get; set; }
    public string? IngestionDomain { get; set; }
    public CloudflareDashboardAccessMode AccessMode { get; set; } = CloudflareDashboardAccessMode.DeployerOnly;
    /// <summary>Comma-separated Cloudflare identities when using ExplicitUsers.</summary>
    public string? AllowedEmails { get; set; }
    public string SessionDuration { get; set; } = "8h";
    public string InstanceType { get; set; } = "standard-1";
    /// <summary>Seconds before shutdown. Zero requests an always-on instance.</summary>
    public int IdleSeconds { get; set; } = 900;
    public bool LiveResources { get; set; } = true;
    public int PollSeconds { get; set; } = 60;
    /// <summary>Opt in to signed restart requests for supported containers for all authorized Dashboard users.</summary>
    public bool AllowRestart { get; set; }
    public bool TelemetryEnabled { get; set; } = true;
    public bool AutomaticTelemetry { get; set; } = true;
    public bool OverrideTelemetry { get; set; }
    public bool ExportWorkerTelemetry { get; set; } = true;
    /// <summary>Optional additional HTTPS OTLP/HTTP destination. Use a separate secret for authentication.</summary>
    public string? ForwardUrl { get; set; }
    /// <summary>Optional existing same-account collector Worker, invoked over a service binding instead of a public URL.</summary>
    public string? ForwardWorker { get; set; }
    public int MaxRequestBytes { get; set; } = 4194304;
    public int MaxLogCount { get; set; } = 10000;
    public int MaxTraceCount { get; set; } = 10000;
    public int MaxMetricsCount { get; set; } = 1000;
    public int MaxConsoleLogCount { get; set; } = 10000;
    public int MaxAttributeLength { get; set; } = 4096;
    public int MaxAttributeCount { get; set; } = 128;
}
