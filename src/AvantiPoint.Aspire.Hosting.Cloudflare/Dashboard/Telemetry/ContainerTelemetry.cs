using System.Security.Cryptography;
using System.Text;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;

/// <summary>Non-sensitive configuration for a generated application Worker.</summary>
internal sealed record ContainerTelemetry(string Endpoint, string ServiceName, string Attributes)
{
    public const string IngestionSecret = "ASPIRE_CF_OTLP_TOKEN";
    public const string RestartSecret = "ASPIRE_CF_RESTART_KEY";

    public static ContainerTelemetry Create(Uri endpoint, string serviceName, string application, string environment)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 ||
            endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/")
        {
            throw new InvalidOperationException("The Cloudflare Dashboard OTLP endpoint must be an HTTPS origin.");
        }
        return new(endpoint.AbsoluteUri, serviceName,
            $"service.namespace={Uri.EscapeDataString(application)}," +
            $"deployment.environment.name={Uri.EscapeDataString(environment)}," +
            $"cloud.provider=cloudflare,cloud.platform=cloudflare.containers");
    }

    public static IReadOnlyDictionary<string, string> CreateSecrets(
        string accountId, string workerName, bool telemetry, string? telemetryToken, bool restart, string? commandToken)
    {
        Dictionary<string, string> secrets = new(StringComparer.Ordinal);
        if (telemetry)
        {
            if (string.IsNullOrWhiteSpace(telemetryToken) || telemetryToken.Any(char.IsControl))
                throw new InvalidOperationException("A Dashboard ingestion credential is required to deploy application telemetry.");
            secrets.Add(IngestionSecret, telemetryToken);
        }
        if (restart)
        {
            if (string.IsNullOrWhiteSpace(commandToken))
                throw new InvalidOperationException("A separate Dashboard command credential is required for application restarts.");
            // Keep the master command key out of the application Worker. An individual
            // Worker receives only the key needed to authenticate its own command.
            var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(commandToken), Encoding.UTF8.GetBytes($"{accountId}\n{workerName}"));
            secrets.Add(RestartSecret, Convert.ToHexStringLower(key));
        }
        return secrets;
    }
}
