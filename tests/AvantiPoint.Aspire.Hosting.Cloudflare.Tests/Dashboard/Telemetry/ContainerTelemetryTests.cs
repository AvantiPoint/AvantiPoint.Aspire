using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing.Generators;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Telemetry;

public class ContainerTelemetryTests
{
    [Theory]
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT")]
    [InlineData("OTEL_EXPORTER_OTLP_HEADERS")]
    [InlineData("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT")]
    [InlineData("OTEL_EXPORTER_OTLP_TRACES_HEADERS")]
    [InlineData("OTEL_SDK_DISABLED")]
    [InlineData("OTEL_CONFIG_FILE")]
    public async Task Custom_exporter_is_never_paired_with_a_Dashboard_token(string key)
    {
        var bindings = await PublishAsync(key);
        Assert.Null(bindings.Telemetry);
        Assert.Contains(key, bindings.Names);
        var worker = WorkerShimGenerator.GenerateWorker("Api", "API", 8080, "10m", bindings);
        Assert.DoesNotContain(ContainerTelemetry.IngestionSecret, worker);
        Assert.DoesNotContain("collector.example.com", worker);
        Assert.DoesNotContain("restartFromDashboard", worker);
    }

    [Theory]
    [InlineData("OTEL_SDK_DISABLED", "true")]
    [InlineData("OTEL_CONFIG_FILE", "otel.yaml")]
    [InlineData("OTEL_EXPERIMENTAL_CONFIG_FILE", "otel.yaml")]
    [InlineData("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "https://traces.example.com")]
    [InlineData("OTEL_EXPORTER_OTLP_LOGS_HEADERS", "Authorization=Bearer%20private")]
    [InlineData("OTEL_EXPORTER_OTLP_METRICS_PROTOCOL", "http/protobuf")]
    [InlineData("OTEL_EXPORTER_OTLP_HEADERS", "Authorization=Bearer%20private")]
    [InlineData("OTEL_EXPORTER_OTLP_HEADERS", "x-otlp-api-key=private,custom=additional")]
    public async Task Loopback_exporter_does_not_erase_explicit_configuration(string key, string value)
    {
        var bindings = await PublishAsync(key, local: true, customValue: value);
        Assert.Null(bindings.Telemetry);
        Assert.Contains(key, bindings.Names);
        var worker = WorkerShimGenerator.GenerateWorker("Api", "API", 8080, "10m", bindings);
        Assert.DoesNotContain(ContainerTelemetry.IngestionSecret, worker);
        Assert.DoesNotContain("private", worker);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Local_dashboard_defaults_are_replaced_without_publishing_local_credentials(bool conflict, bool replace)
    {
        var bindings = await PublishAsync(conflict ? "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT" : null,
            local: true, replace: replace);
        Assert.NotNull(bindings.Telemetry);
        Assert.Equal(["OTEL_SERVICE_NAME"], bindings.Names);
        var worker = WorkerShimGenerator.GenerateWorker("Api", "API", 8080, "10m", bindings);
        Assert.Contains(ContainerTelemetry.IngestionSecret, worker);
        Assert.DoesNotContain("private", worker);
    }

    [Fact]
    public async Task Custom_retry_policy_remains_an_application_binding()
    {
        const string retry = "OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY";
        var bindings = await PublishAsync(retry);
        Assert.False(bindings.EnableInMemoryRetry);
        Assert.Contains(retry, bindings.Names);
        Assert.NotNull(bindings.Telemetry);
    }

    [Fact]
    public async Task Explicit_override_switches_the_entire_exporter_but_preserves_service_name()
    {
        var bindings = await PublishAsync("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", replace: true);
        Assert.NotNull(bindings.Telemetry);
        Assert.Equal("https://ingest.example.com/", bindings.Telemetry.Endpoint);
        Assert.Contains("OTEL_SERVICE_NAME", bindings.Names);
        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", bindings.Names);
    }

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    public async Task Automatic_telemetry_requires_an_enabled_deployment(
        bool publish, bool enabled, bool automatic, bool expected)
    {
        var bindings = await PublishAsync(null, publish, enabled, automatic);
        Assert.Equal(expected, bindings.Telemetry is not null);
        Assert.Null(bindings.RestartWorker);
    }

    [Theory]
    [InlineData("http://dashboard.invalid")]
    [InlineData("https://user:pw@dashboard.invalid")]
    [InlineData("https://dashboard.invalid/?token=secret")]
    [InlineData("https://dashboard.invalid/v1/metrics")]
    public void Ingestion_must_be_an_https_origin(string uri)
        => Assert.Throws<InvalidOperationException>(() => ContainerTelemetry.Create(new Uri(uri), "orders", "shop", "test"));

    [Fact]
    public void Deployment_requires_distinct_per_worker_management_credentials()
    {
        var orders = ContainerTelemetry.CreateSecrets("account", "orders", false, null, true, "command-root");
        var users = ContainerTelemetry.CreateSecrets("account", "users", false, null, true, "command-root");
        Assert.NotEqual(orders[ContainerTelemetry.RestartSecret], users[ContainerTelemetry.RestartSecret]);
        Assert.DoesNotContain("command-root", orders.Values);
        Assert.Throws<InvalidOperationException>(() => ContainerTelemetry.CreateSecrets("account", "api", false, null, true, null));
        Assert.Throws<InvalidOperationException>(() => ContainerTelemetry.CreateSecrets("account", "api", true, null, false, null));
    }

    private static async Task<ContainerBindings> PublishAsync(
        string? customKey, bool publish = true, bool enabled = true, bool automatic = true, bool replace = false,
        bool local = false, string customValue = "https://collector.example.com")
    {
        var builder = DistributedApplication.CreateBuilder(publish ? ["--operation", "publish", "--output-path", "."] : Array.Empty<string>());
        var environment = builder.AddCloudflareEnvironment();
        environment.Resource.Dashboard = new DashboardDeployment
        {
            ApplicationName = "shop", EnvironmentName = "test", TelemetryEnabled = enabled,
            IngestionEndpoint = new Uri("https://ingest.example.com"),
            AutomaticTelemetry = automatic, OverrideTelemetry = replace
        };
        var app = builder.AddResource(new ProjectResource("orders"))
            .WithEnvironment("OTEL_SERVICE_NAME", "orders")
            .PublishAsCloudflareContainer(environment);
        if (local)
            app.WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317")
                .WithEnvironment("OTEL_EXPORTER_OTLP_PROTOCOL", "grpc")
                .WithEnvironment("OTEL_EXPORTER_OTLP_HEADERS", "x-otlp-api-key=private");
        if (customKey is not null)
            app.WithEnvironment(customKey, customValue);
        return await ContainerEnvironment.CollectBindingNamesAsync(app.Resource, builder.ExecutionContext, TestContext.Current.CancellationToken);
    }
}
