using System.Diagnostics;
using System.Security.Cryptography;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Hosting;

/// <summary>
/// Owns the lifetime of the official Dashboard in the Cloudflare container.
/// A failed companion exits the instance so that the Durable Object can start a clean pair.
/// </summary>
internal sealed class DashboardProcess(
    IConfiguration configuration,
    IHostApplicationLifetime lifetime,
    ILogger<DashboardProcess> logger) : BackgroundService
{
    public static void Register(WebApplicationBuilder builder)
    {
        if (!builder.Configuration.GetValue<bool>("CF_DASHBOARD_SUPERVISE"))
            return;

        // This credential is private to one container lifetime. It is never a Worker variable.
        builder.Configuration["Dashboard:ResourceServiceClient:ApiKey"] =
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        builder.Services.AddHostedService<DashboardProcess>();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // End the long-lived gRPC streams before Kestrel starts draining connections on SIGTERM.
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);

        // Wait until Kestrel has bound the private gRPC port before the Dashboard can become ready.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(shutdown.Token);

        using var dashboard = Process.Start(CreateStartInfo(configuration))
            ?? throw new InvalidOperationException("Unable to start the Microsoft Aspire Dashboard.");
        try
        {
            await dashboard.WaitForExitAsync(shutdown.Token);
            if (!shutdown.IsCancellationRequested)
            {
                logger.LogError("The Aspire Dashboard stopped with code {ExitCode}. Stopping the container.", dashboard.ExitCode);
                Environment.ExitCode = 1;
                lifetime.StopApplication();
            }
        }
        finally
        {
            if (!dashboard.HasExited)
            {
                dashboard.Kill();
                await dashboard.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(IConfiguration configuration)
    {
        var start = new ProcessStartInfo("/app/Aspire.Dashboard") { WorkingDirectory = "/app", UseShellExecute = false };
        // Do not inherit Cloudflare API tokens, credentials, management flags or the base image's
        // legacy gRPC/MCP endpoints. Frontend authentication is exclusively at the Access Worker.
        var env = start.Environment;
        env.Clear();
        env["DOTNET_RUNNING_IN_CONTAINER"] = "true";
        env["ASPNETCORE_URLS"] = "http://+:18888";
        env["ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED"] = "true";
        env["Dashboard__Frontend__AuthMode"] = "Unsecured";
        env["Dashboard__Frontend__DisableWebSocketCompression"] = "true";
        env["Dashboard__Api__Disabled"] = "true";
        env["Dashboard__UI__DisableImport"] = "true";
        env["ASPIRE_DASHBOARD_PERSISTENCE_MODE"] = "None";
        env["ASPIRE_DASHBOARD_APPLICATION_NAME"] = configuration["CF_DASHBOARD_APPLICATION"];
        env["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"] = "http://127.0.0.1:18891";
        env["Dashboard__ResourceServiceClient__AuthMode"] = "ApiKey";
        env["Dashboard__ResourceServiceClient__ApiKey"] = RequireKey(configuration, "Dashboard:ResourceServiceClient:ApiKey");
        env["ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL"] = "http://+:18890";
        env["Dashboard__Otlp__AuthMode"] = "ApiKey";
        env["Dashboard__Otlp__PrimaryApiKey"] = RequireKey(configuration, "Dashboard:Otlp:PrimaryApiKey");
        foreach (var limit in new[]
        {
            "TelemetryLimits:MaxLogCount", "TelemetryLimits:MaxTraceCount", "TelemetryLimits:MaxMetricsCount",
            "TelemetryLimits:MaxAttributeCount", "TelemetryLimits:MaxAttributeLength", "TelemetryLimits:MaxSpanEventCount",
            "TelemetryLimits:MaxResourceCount", "Frontend:MaxConsoleLogCount"
        })
        {
            if (configuration[$"Dashboard:{limit}"] is { } value)
            {
                if (!int.TryParse(value, out var count) || count <= 0)
                    throw new InvalidOperationException($"Dashboard setting {limit} must be a positive integer.");
                env[$"Dashboard__{limit.Replace(":", "__")}"] = value;
            }
        }

        return start;
    }

    private static string RequireKey(IConfiguration configuration, string name)
        => configuration[name] is { Length: >= 32 } key && !string.IsNullOrWhiteSpace(key)
            ? key
            : throw new InvalidOperationException($"A private key for {name} is required to start the Dashboard.");
}
