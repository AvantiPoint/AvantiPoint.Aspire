using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;

internal static class DashboardPlanner
{
    public static async Task<DashboardDeployment> CreateAsync(CloudflareEnvironmentResource environment,
        PipelineStepContext step, string account, DashboardApiClient client)
    {
        var options = environment.DashboardOptions;
        var host = step.Services.GetRequiredService<IHostEnvironment>();
        // Aspire derives this from the AppHost directory for guest languages. The host
        // assembly alone can be shared by unrelated TypeScript applications.
        var application = options.ApplicationName
            ?? step.Services.GetService<IConfiguration>()?["AppHost:DashboardApplicationName"]
            ?? host.ApplicationName;
        var name = options.EnvironmentName ?? $"{environment.Name}-{host.EnvironmentName}";
        Validate(options, application, name, account);

        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', account, application, name))))[..24];
        var worker = "aspire-" + id;
        string? suffix = null;
        if (options.Domain is null || (options.TelemetryEnabled && options.IngestionDomain is null))
        {
            var subdomain = await client.SendAsync(HttpMethod.Get, $"accounts/{account}/workers/subdomain", null, step.CancellationToken).ConfigureAwait(false);
            if (!subdomain.TryGetProperty("subdomain", out var child) || string.IsNullOrEmpty(child.GetString()))
                throw new InvalidOperationException("Enable a workers.dev subdomain or provide Dashboard and ingestion custom domains.");
            suffix = $"{child.GetString()}.workers.dev";
        }
        var browser = Endpoint(options.Domain ?? $"{worker}.{suffix}");
        var otlp = Endpoint(options.IngestionDomain ?? $"{worker}-otlp.{suffix ?? "disabled.invalid"}");
        if (browser == otlp)
            throw new InvalidOperationException("The browser and telemetry domains must be different.");
        if (options.ForwardUrl is { } target && (!Uri.TryCreate(target, UriKind.Absolute, out var forward) ||
            forward.Scheme != Uri.UriSchemeHttps || forward.UserInfo.Length != 0 || forward.Query.Length != 0 ||
            forward.Fragment.Length != 0 || forward.Host == browser.Host || forward.Host == otlp.Host ||
            forward.IsLoopback || forward.HostNameType != UriHostNameType.Dns))
            throw new InvalidOperationException("Use a separate HTTPS OTLP base URL without credentials, query or fragment.");

        var scripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in step.Model.Resources)
        {
            if (resource is CloudflareWorkerResource app && ReferenceEquals(app.Environment, environment))
            {
                if (WorkerScriptName.Resolve(app.WorkerDirectory) is { } script)
                {
                    scripts[script] = app.WorkerDirectory;
                    names.Add(script);
                }
                else if (options.TelemetryEnabled && options.ExportWorkerTelemetry)
                    throw new InvalidOperationException($"Cannot determine the deployed name of Worker '{app.Name}'. Set name in Wrangler configuration or opt out of Worker telemetry export.");
            }
            foreach (var annotation in resource.Annotations.OfType<CloudflareContainerAnnotation>())
                if (ReferenceEquals(annotation.Environment, environment)) names.Add(annotation.WorkerName);
        }
        if (options.ForwardWorker is { } destination &&
            (options.ForwardUrl is not null || !Regex.IsMatch(destination, @"\A[a-z0-9][a-z0-9-]{0,62}\z") ||
             names.Contains(destination) || destination == worker || destination == worker + "-otlp"))
            throw new InvalidOperationException("Select one existing collector Worker outside this deployment or a separate OTLP URL.");
        if (names.Contains(worker) || names.Contains(worker + "-otlp"))
            throw new InvalidOperationException("An application Worker name conflicts with the Dashboard.");
        var output = step.Services.GetService<IOptions<PipelineOptions>>()?.Value.OutputPath;
        if (string.IsNullOrWhiteSpace(output)) output = Path.Combine(host.ContentRootPath, "obj", "cloudflare");
        return new DashboardDeployment
        {
            WorkerName = worker, AccountId = account, ApplicationName = application, EnvironmentName = name,
            Directory = Path.Combine(Path.GetFullPath(output), worker), BrowserEndpoint = browser, IngestionEndpoint = otlp,
            AllowRestart = options.AllowRestart, TelemetryEnabled = options.TelemetryEnabled,
            AutomaticTelemetry = options.AutomaticTelemetry && options.TelemetryEnabled, OverrideTelemetry = options.OverrideTelemetry,
            ExportWorkerTelemetry = options.ExportWorkerTelemetry && options.TelemetryEnabled,
            WorkerNames = names.Order(StringComparer.Ordinal).ToArray(), WorkerDirectories = scripts
        };
    }

    private static Uri Endpoint(string hostname)
    {
        if (hostname.Length > 253 || hostname != hostname.ToLowerInvariant() || !hostname.Contains('.') ||
            hostname.Split('.').Any(label => !Regex.IsMatch(label, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")) ||
            Uri.CheckHostName(hostname) != UriHostNameType.Dns)
            throw new InvalidOperationException("Enter a lowercase DNS hostname without scheme, path, wildcard or port.");
        return new Uri($"https://{hostname}/");
    }

    internal static void Validate(CloudflareDashboardOptions options, string application, string environment, string account)
    {
        if (!Regex.IsMatch(account, @"\A[0-9a-f]{32}\z") ||
            new[] { application, environment }.Any(s => !Regex.IsMatch(s, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}\z")))
            throw new InvalidOperationException("A Cloudflare account ID and stable application and environment names (letters, digits, dots, underscores, dashes) are required.");
        foreach (var domain in new[] { options.Domain, options.IngestionDomain })
        {
            if (domain is null) continue;
            Endpoint(domain);
            if (domain == "workers.dev" || domain.EndsWith(".workers.dev", StringComparison.Ordinal))
                throw new InvalidOperationException("Leave the hostname unset to use the assigned workers.dev address.");
        }
        if (options.InstanceType is not ("lite" or "basic" or "standard-1" or "standard-2" or "standard-3" or "standard-4"))
            throw new InvalidOperationException("Select a supported Cloudflare Container instance type.");
        if (options.IdleSeconds is < 0 or > 21600 || options.PollSeconds is < 10 or > 3600)
            throw new InvalidOperationException("Use 0–21600 seconds for idle shutdown and 10–3600 seconds for live status polling.");
        if (!options.LiveResources && options.AllowRestart)
            throw new InvalidOperationException("Restart requires live resource discovery.");
        if (options.MaxRequestBytes is < 1 or > 8388608 || new[] { options.MaxLogCount, options.MaxTraceCount, options.MaxMetricsCount,
            options.MaxConsoleLogCount, options.MaxAttributeCount, options.MaxAttributeLength }.Any(v => v is < 1 or > 1000000))
            throw new InvalidOperationException("Use positive retention limits up to 1,000,000 and OTLP requests no larger than 8 MiB.");
    }
}
