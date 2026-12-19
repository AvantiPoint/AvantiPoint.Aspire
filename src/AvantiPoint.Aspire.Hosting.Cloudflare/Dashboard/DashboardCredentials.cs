using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;
using Microsoft.Extensions.Configuration;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;

/// <summary>Never stored in the deployment model, configuration output or pipeline summary.</summary>
internal static class DashboardCredentials
{
    internal static string AccessEmails(DashboardAccessBinding binding, CloudflareDashboardAccessMode mode)
        => JsonSerializer.Serialize(binding.Emails.Length == 0 && mode == CloudflareDashboardAccessMode.AccountMembers
            ? new[] { "*" } : binding.Emails);

    internal static Dictionary<string, string> Resolve(DashboardDeployment plan, CloudflareDashboardOptions options,
        IConfiguration config, string deployToken)
    {
        var secrets = new Dictionary<string, string>();
        string? Read(string suffix)
        {
            var value = config[$"CLOUDFLARE_DASHBOARD_{suffix}"];
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        string Required(string suffix) => Read(suffix) ?? throw new InvalidOperationException(
            $"Set CLOUDFLARE_DASHBOARD_{suffix} for the selected Dashboard features. Never reuse the deployment credential.");
        if (options.LiveResources) secrets["RESOURCE_READ_TOKEN"] = Required("READ_TOKEN");
        if (options.AllowRestart)
        {
            var commandKey = Required("COMMAND_TOKEN");
            if (commandKey.Length < 32) throw new InvalidOperationException("Dashboard command signing requires at least 32 random characters.");
            secrets["RESOURCE_COMMAND_TOKEN"] = commandKey;
        }
        if (plan.TelemetryEnabled)
        {
            // A domain-separated per-deployment MAC is stable across re-deploys. Only the MAC
            // reaches the applications, never its key or any credential with management rights.
            var key = Read("OTLP_KEY") ?? Convert.ToHexString(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(deployToken), Encoding.UTF8.GetBytes("aspire-cloudflare-otlp-v1/" + plan.WorkerName)));
            secrets["OTLP_KEY"] = key;
            if (Read("OTLP_PREVIOUS_KEY") is { } previous) secrets["OTLP_PREVIOUS_KEY"] = previous;
            foreach (var token in secrets.Where(pair => pair.Key.StartsWith("OTLP_", StringComparison.Ordinal)))
                if (!Regex.IsMatch(token.Value, @"\A[A-Za-z0-9._~-]{32,256}\z", RegexOptions.CultureInvariant))
                    throw new InvalidOperationException("OTLP keys must contain 32–256 URL-safe characters.");
            if ((options.ForwardUrl is not null || options.ForwardWorker is not null) && Read("FORWARD_AUTHORIZATION") is { } authorization)
                secrets["FORWARD_AUTHORIZATION"] = authorization;
        }
        var credentials = secrets.Values.Append(deployToken).ToArray();
        if (credentials.Distinct(StringComparer.Ordinal).Count() != credentials.Length ||
            credentials.Any(value => value.Contains('\n') || value.Contains('\r')) ||
            secrets.TryGetValue("FORWARD_AUTHORIZATION", out var header) &&
                credentials.Where(c => c != header).Any(c => header.Contains(c, StringComparison.Ordinal)))
            throw new InvalidOperationException("Dashboard credentials must be distinct, single-line values.");

        plan.TelemetryToken = secrets.GetValueOrDefault("OTLP_KEY");
        plan.CommandToken = secrets.GetValueOrDefault("RESOURCE_COMMAND_TOKEN");
        // Wrangler preserves secrets omitted during deployment. Explicitly overwrite disabled
        // capabilities so old credentials cannot keep working after revocation.
        foreach (var name in new[] { "OTLP_KEY", "OTLP_PREVIOUS_KEY", "RESOURCE_READ_TOKEN", "RESOURCE_COMMAND_TOKEN", "FORWARD_AUTHORIZATION" })
            secrets.TryAdd(name, "");
        return secrets;
    }
}
