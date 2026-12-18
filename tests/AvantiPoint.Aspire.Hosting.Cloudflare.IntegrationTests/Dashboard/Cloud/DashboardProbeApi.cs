using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

/// <summary>A standalone ASP.NET service. The AppHost supplies all exporter settings at deployment.</summary>
internal static class DashboardProbeApi
{
    public static async Task CreateAsync(DirectoryInfo workspace, CancellationToken ct)
    {
        // Keep the API, the linked playground defaults and the AppHost in sibling folders
        // so that no SDK compile glob includes another project's source or build output.
        var api = workspace.CreateSubdirectory("Api");
        var defaults = workspace.CreateSubdirectory("Defaults");
        var repository = FindRepository();
        File.Copy(Path.Combine(repository, "Directory.Packages.props"), Path.Combine(api.FullName, "Directory.Packages.props"));
        foreach (var file in new[] { "ServiceDefaults.cs", "ServiceDefaults.props" })
            File.Copy(Path.Combine(repository, "samples", "playground", file), Path.Combine(defaults.FullName, file));

        await File.WriteAllTextAsync(Path.Combine(api.FullName, "Api.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <Import Project="../Defaults/ServiceDefaults.props" />
              <ItemGroup>
                <PackageReference Include="OpenTelemetry.Instrumentation.AspNetCore" />
              </ItemGroup>
            </Project>
            """, ct);
        await File.WriteAllTextAsync(Path.Combine(api.FullName, "Program.cs"), """
            using System.Diagnostics.Metrics;
            using CloudflarePlayground;
            using OpenTelemetry.Metrics;
            using OpenTelemetry.Trace;

            // Shorten the collection window for the live test. Use the real service defaults
            // to detect and configure OTLP only when the generated Worker supplies it.
            Environment.SetEnvironmentVariable("OTEL_METRIC_EXPORT_INTERVAL", "5000");
            var builder = WebApplication.CreateBuilder(args);
            builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
            builder.AddServiceDefaults();
            builder.Services.AddOpenTelemetry()
                .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation().AddMeter("DashboardProbe"))
                .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation());

            var app = builder.Build();
            using var meter = new Meter("DashboardProbe");
            var requests = meter.CreateCounter<long>("dashboard.probe.requests");
            var startupId = Guid.NewGuid().ToString("N");
            app.MapGet("/traffic", (HttpResponse response) =>
            {
                requests.Add(1);
                app.Logger.LogInformation("Dashboard API isolated probe {StartupId}", startupId);
                response.Headers.CacheControl = "no-store";
                return Results.Text(startupId);
            });
            app.Run();
            """, ct);
    }

    public static async Task VerifyAsync(DirectoryInfo workspace, string dashboard, string application,
        IEnumerable<string> secrets, CancellationToken ct)
    {
        var directory = Path.Combine(workspace.FullName, "Api", "obj", "cloudflare");
        var worker = application + "-api";
        if (!File.Exists(Path.Combine(directory, "app", "Api.dll")))
            throw new InvalidOperationException("The API container has no published ASP.NET application.");
        foreach (var file in new[] { "Dockerfile", "wrangler.jsonc", "package.json", "worker.js" })
        {
            var content = await File.ReadAllTextAsync(Path.Combine(directory, file), ct);
            if (secrets.Any(value => content.Contains(value, StringComparison.Ordinal)))
                throw new InvalidOperationException($"API artifact {file} contains a test credential.");
        }

        using var inventory = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dashboard, "resources.json"), ct));
        var resource = inventory.RootElement.GetProperty("resources").EnumerateArray()
            .Single(entry => entry.GetProperty("name").GetString() == "api");
        if (resource.GetProperty("type").GetString() != "Container" ||
            resource.GetProperty("cloudflareId").GetString() != worker ||
            resource.GetProperty("properties").GetProperty("containerApplication").GetString() != worker + "-apicontainer")
            throw new InvalidOperationException("The Dashboard did not map the API to its Cloudflare container.");

        using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "wrangler.jsonc"), ct));
        var binding = config.RootElement.GetProperty("durable_objects").GetProperty("bindings").EnumerateArray().Single();
        if (config.RootElement.GetProperty("name").GetString() != worker ||
            binding.GetProperty("name").GetString() != "API_CONTAINER" ||
            binding.GetProperty("class_name").GetString() != "ApiContainer" ||
            config.RootElement.GetProperty("containers").EnumerateArray().Single().GetProperty("max_instances").GetInt32() != 1)
            throw new InvalidOperationException("Unexpected API Worker or Durable Object configuration.");

        using var dashboardConfig = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dashboard, "wrangler.jsonc"), ct));
        var ingestionHost = dashboardConfig.RootElement.GetProperty("vars").GetProperty("OTLP_HOST").GetString();
        var shim = await File.ReadAllTextAsync(Path.Combine(directory, "worker.js"), ct);
        string[] expected =
        [
            $"OTEL_EXPORTER_OTLP_ENDPOINT = \"https://{ingestionHost}/\"",
            "OTEL_EXPORTER_OTLP_PROTOCOL = \"http/protobuf\"",
            "OTEL_EXPORTER_OTLP_HEADERS = \"Authorization=Bearer%20\" + encodeURIComponent(token)",
            "env.ASPIRE_CF_OTLP_TOKEN", "OTEL_SERVICE_NAME ??= \"api\"",
            $"service.namespace={application},deployment.environment.name=isolated",
            "env.ASPIRE_CF_RESTART_KEY", "/_aspire/restart", "getContainer(env.API_CONTAINER)"
        ];
        foreach (var fragment in expected)
            if (!shim.Contains(fragment, StringComparison.Ordinal))
                throw new InvalidOperationException($"The API Worker is missing the generated configuration for {fragment}.");
    }

    private static string FindRepository()
    {
        foreach (var path in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "AvantiPoint.Aspire.slnx")))
                    return directory.FullName;
        throw new InvalidOperationException("Run the published Dashboard tests from the checkout containing the playground.");
    }
}
