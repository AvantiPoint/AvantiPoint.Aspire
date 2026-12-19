using System.Globalization;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;

internal static class DashboardArtifacts
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static async Task ResolveSharedEndpointsAsync(DashboardDeployment plan, SharedDashboardResource shared,
        DistributedApplicationExecutionContext execution, CancellationToken ct)
    {
        var inventory = plan.SharedInventory ?? throw new InvalidOperationException("Publish the shared Dashboard before deploying.");
        foreach (var (app, member) in shared.Members)
        {
            if (member.PublicUrl is null) continue;
            var value = await member.PublicUrl.GetValueAsync(new ValueProviderContext
            {
                ExecutionContext = execution, Caller = app
            }, ct).ConfigureAwait(false);
            if (!AzureContainerAppEndpoint.TryGetOrigin(value, out var origin))
                throw new InvalidOperationException($"Azure did not supply a public Container Apps HTTPS origin for '{app.Name}'.");
            inventory.Resources.Single(r => r.Name == app.Name && r.Type == "AzureContainerApp")
                .Endpoints["https"] = origin.AbsoluteUri;
        }
        await File.WriteAllTextAsync(Path.Combine(plan.Directory, "resources.json"), JsonSerializer.Serialize(inventory, Json), ct)
            .ConfigureAwait(false);
    }

    public static async Task WriteContainerAsync(string directory, string imageReference, DashboardInventory inventory, CancellationToken ct)
    {
        var assembly = typeof(DashboardArtifacts).Assembly;
        const string prefix = "Dashboard.Service.";
        Directory.CreateDirectory(directory);
        string folder = Directory.CreateDirectory(Path.Combine(directory, "resource-service")).FullName;
        var runtime = assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (!runtime.Contains(prefix + "AvantiPoint.Aspire.Cloudflare.ResourceService.dll"))
            throw new InvalidOperationException("The Cloudflare hosting package is missing its Dashboard Resource Service.");
        foreach (var name in runtime)
        {
            await using var input = assembly.GetManifestResourceStream(name)!;
            await using var output = File.Create(Path.Combine(folder, name[prefix.Length..]));
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "resources.json"), JsonSerializer.Serialize(inventory, Json), ct).ConfigureAwait(false);
        var dockerfile = Asset("Dockerfile").Replace("__DASHBOARD_IMAGE__", imageReference, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(directory, "Dockerfile"), dockerfile, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(directory, ".dockerignore"), "*\n!resources.json\n!resource-service/\n!resource-service/**\n", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(directory, "worker.mjs"), Asset("worker.mjs"), ct).ConfigureAwait(false);
    }

    private static string Asset(string name)
    {
        using var stream = typeof(DashboardArtifacts).Assembly.GetManifestResourceStream("Dashboard.Assets." + name)
            ?? throw new InvalidOperationException($"Missing packaged Dashboard asset {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // Access application identifiers are not known until deploy. A standalone publish has
    // no valid audience and is deliberately incapable of authorizing any browser session.
    public static async Task WriteWorkersAsync(DashboardDeployment plan, CloudflareDashboardOptions options,
        DashboardAccessBinding? access, CancellationToken ct)
    {
        static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
        var container = new Dictionary<string, string>
        {
            ["CF_DASHBOARD_ACCOUNT_ID"] = plan.AccountId,
            ["CF_DASHBOARD_APPLICATION"] = plan.ApplicationName,
            ["CF_DASHBOARD_ENVIRONMENT"] = plan.EnvironmentName,
            ["CF_DASHBOARD_ALLOW_RESTART"] = plan.AllowRestart ? "true" : "false",
            ["CF_DASHBOARD_POLL_SECONDS"] = Number(options.PollSeconds),
            ["Dashboard__TelemetryLimits__MaxLogCount"] = Number(options.MaxLogCount),
            ["Dashboard__TelemetryLimits__MaxTraceCount"] = Number(options.MaxTraceCount),
            ["Dashboard__TelemetryLimits__MaxMetricsCount"] = Number(options.MaxMetricsCount),
            ["Dashboard__TelemetryLimits__MaxAttributeCount"] = Number(options.MaxAttributeCount),
            ["Dashboard__TelemetryLimits__MaxAttributeLength"] = Number(options.MaxAttributeLength),
            ["Dashboard__Frontend__MaxConsoleLogCount"] = Number(options.MaxConsoleLogCount)
        };
        var config = Worker(plan.WorkerName, options.Domain);
        if (options.ForwardWorker is { } collector && plan.TelemetryEnabled)
            config["services"] = new[] { new { binding = "FORWARD", service = collector } };
        config["vars"] = new
        {
            CF_DASHBOARD_OWNER = plan.WorkerName,
            DEPLOYMENT_ID = plan.WorkerName,
            DASHBOARD_HOST = plan.BrowserEndpoint.Host,
            OTLP_HOST = plan.IngestionEndpoint.Host,
            ACCESS_ISSUER = access?.Issuer ?? "",
            ACCESS_AUD = access?.Audience ?? "",
            TELEMETRY_ENABLED = plan.TelemetryEnabled ? "true" : "false",
            CONTAINER_ENV = JsonSerializer.Serialize(container),
            IDLE_SECONDS = Number(options.IdleSeconds),
            OTLP_MAX_BYTES = Number(options.MaxRequestBytes),
            FORWARD_URL = options.ForwardUrl ?? ""
        };
        config["containers"] = new[] { new { name = plan.WorkerName, class_name = "DashboardContainer", image = "./Dockerfile",
            max_instances = 1, instance_type = options.InstanceType } };
        config["durable_objects"] = new { bindings = new[] { new { name = "DASHBOARD", class_name = "DashboardContainer" } } };
        config["migrations"] = new[] { new { tag = "v1", new_sqlite_classes = new[] { "DashboardContainer" } } };
        config["triggers"] = new { crons = options.IdleSeconds == 0 ? new[] { "*/5 * * * *" } : Array.Empty<string>() };
        await WriteConfigAsync(plan.Directory, config, ct).ConfigureAwait(false);

        if (!plan.TelemetryEnabled) return;
        Directory.CreateDirectory(plan.IngestionDirectory);
        var facade = Worker(plan.IngestionWorkerName, options.IngestionDomain);
        facade["vars"] = new { CF_DASHBOARD_OWNER = plan.IngestionWorkerName, OTLP_HOST = plan.IngestionEndpoint.Host };
        facade["services"] = new[] { new { binding = "TARGET", service = plan.WorkerName } };
        await File.WriteAllTextAsync(Path.Combine(plan.IngestionDirectory, "worker.mjs"), Asset("ingestion.mjs"), ct).ConfigureAwait(false);
        await WriteConfigAsync(plan.IngestionDirectory, facade, ct).ConfigureAwait(false);
    }

    private static Dictionary<string, object> Worker(string name, string? customDomain) => new()
    {
        ["name"] = name, ["main"] = "worker.mjs", ["compatibility_date"] = "2026-10-01",
        ["workers_dev"] = customDomain is null, ["preview_urls"] = false,
        // Attach custom domains separately with DNS replacement forbidden.
        ["routes"] = Array.Empty<object>(),
        ["observability"] = new { enabled = false }
    };

    private static Task WriteConfigAsync(string directory, Dictionary<string, object> config, CancellationToken ct)
        => File.WriteAllTextAsync(Path.Combine(directory, "wrangler.jsonc"), JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }), ct);
}
