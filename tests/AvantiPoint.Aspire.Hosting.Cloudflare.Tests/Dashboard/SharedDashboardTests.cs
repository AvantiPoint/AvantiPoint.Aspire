using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Azure;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Pages;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard;

public class SharedDashboardTests
{
    [Fact]
    public async Task Inventory_links_Pages_to_the_enrolled_Azure_API_only_in_its_own_Dashboard()
    {
        var builder = PublishBuilder();
        var cf = builder.AddCloudflareEnvironment();
        var other = builder.AddCloudflareEnvironment("other");
        var shared = cf.AddSharedDashboard("dashboard");
        var azure = builder.AddAzureContainerAppEnvironment("azure");
        var secret = builder.AddParameter("private", () => throw new InvalidOperationException("Never resolve"), secret: true);
        var api = builder.AddContainer("api", "example")
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints()
            .WithComputeEnvironment(azure)
            .WithEnvironment("PRIVATE_TOKEN", secret)
            .WithEnvironment("CONFIG", "private-value")
            .WithSharedDashboard(shared, healthPath: "/health");
        builder.AddContainer("unrelated", "example").WithComputeEnvironment(azure);
        builder.AddViteApp("site", ".").PublishAsCloudflarePages(cf).WithReferenceRelationship(api.Resource);
        builder.AddViteApp("foreign", ".").PublishAsCloudflarePages(other).WithReferenceRelationship(api.Resource);

        Assert.True(cf.Resource.DashboardOptions.Enabled);
        var inventory = await BuildAsync(builder, cf);
        var entries = inventory.Resources.ToDictionary(resource => resource.Name);
        Assert.Equal("AzureContainerAppEnvironment", entries["azure"].Type);
        Assert.Equal("AzureContainerApp", entries["api"].Type);
        Assert.Equal("azure", entries["api"].Parent);
        Assert.Null(entries["api"].CloudflareId);
        Assert.Empty(entries["api"].Endpoints);
        Assert.Equal("/health", entries["api"].Properties["health.path"]);
        Assert.Equal("api", entries["api"].Properties["service.name"]);
        Assert.Equal("Pages", entries["site"].Type);
        Assert.Equal("cloudflare", entries["site"].Parent);
        Assert.Contains("api", entries["site"].References);
        Assert.DoesNotContain("unrelated", entries.Keys);
        Assert.DoesNotContain("foreign", entries.Keys);
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(inventory));

        var isolated = await BuildAsync(builder, other);
        Assert.DoesNotContain(isolated.Resources, resource => resource.Name is "api" or "azure" or "site");
        Assert.Empty(Assert.Single(isolated.Resources, resource => resource.Name == "foreign").References);
    }

    [Fact]
    public async Task Azure_references_include_later_enrollments_and_only_same_dashboard_dependencies()
    {
        var builder = PublishBuilder();
        var cf = builder.AddCloudflareEnvironment();
        var other = builder.AddCloudflareEnvironment("other");
        var shared = cf.AddSharedDashboard("dashboard");
        var azure = builder.AddAzureContainerAppEnvironment("azure");
        var api = builder.AddContainer("api", "example").WithComputeEnvironment(azure).WithSharedDashboard(shared);
        var backend = builder.AddContainer("backend", "example").WithComputeEnvironment(azure).WithSharedDashboard(shared);
        var worker = builder.AddContainer("worker", "example").WithComputeEnvironment(azure).WithSharedDashboard(shared);
        var unrelated = builder.AddContainer("unrelated", "example").WithComputeEnvironment(azure);
        var site = builder.AddViteApp("site", ".").PublishAsCloudflarePages(cf);
        var foreign = builder.AddViteApp("foreign", ".").PublishAsCloudflarePages(other);
        api.WithReferenceRelationship(backend.Resource).WithReferenceRelationship(site.Resource)
            .WithReferenceRelationship(unrelated.Resource).WithReferenceRelationship(foreign.Resource)
            .WaitFor(backend).WaitFor(worker);

        var inventory = await BuildAsync(builder, cf);
        var entry = Assert.Single(inventory.Resources, resource => resource.Name == "api");
        Assert.Equal(["backend", "site", "worker"], entry.References);
    }

    [Fact]
    public async Task Azure_exporter_uses_the_Dashboard_destination_and_a_separate_secret_parameter()
    {
        var builder = PublishBuilder();
        const string ingestionKey = "private-otlp-test-credential-123456789";
        builder.Configuration["CLOUDFLARE_DASHBOARD_OTLP_KEY"] = ingestionKey;
        builder.Configuration["CLOUDFLARE_DASHBOARD_READ_TOKEN"] = "private-read-token";
        var shared = builder.AddCloudflareEnvironment().AddSharedDashboard("dashboard");
        var azure = builder.AddAzureContainerAppEnvironment("azure");
        var api = builder.AddContainer("api", "example")
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints()
            .WithComputeEnvironment(azure)
            .WithSharedDashboard(shared);

        await using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var ct = TestContext.Current.CancellationToken;
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, model), ct);
        var variables = await EnvironmentAsync(builder, api.Resource);
        var endpoint = Assert.IsType<ParameterResource>(variables["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var headers = Assert.IsType<ParameterResource>(variables["OTEL_EXPORTER_OTLP_HEADERS"]);
        var attributes = Assert.IsType<ParameterResource>(variables["OTEL_RESOURCE_ATTRIBUTES"]);
        Assert.True(headers.Secret);
        Assert.Equal("http/protobuf", variables["OTEL_EXPORTER_OTLP_PROTOCOL"]);
        Assert.Equal("api", variables["OTEL_SERVICE_NAME"]);

        var plan = new DashboardDeployment
        {
            ApplicationName = "hybrid", EnvironmentName = "test", WorkerName = "dashboard",
            IngestionEndpoint = new Uri("https://ingest.example.com/"),
            TelemetryEnabled = true, AutomaticTelemetry = true
        };
        var context = new CloudflarePublishContext
        {
            Environment = shared.Resource.Parent,
            Step = new PipelineStepContext
            {
                ReportingStep = null!,
                PipelineContext = new PipelineContext(model, builder.ExecutionContext, app.Services, NullLogger.Instance, ct)
            }
        };
        await shared.Resource.BindAsync(plan, context, "private-deploy-token");
        Assert.Equal(plan.IngestionEndpoint.AbsoluteUri, await endpoint.GetValueAsync(ct));
        Assert.Equal($"Authorization=Bearer%20{ingestionKey}", await headers.GetValueAsync(ct));
        var resourceAttributes = await attributes.GetValueAsync(ct);
        Assert.Contains("service.namespace=hybrid", resourceAttributes);
        Assert.Contains("deployment.environment.name=test", resourceAttributes);
        Assert.Contains("cloud.provider=azure", resourceAttributes);
        Assert.DoesNotContain(ingestionKey, JsonSerializer.Serialize(plan));
    }

    [Theory]
    [InlineData(true, "OTEL_EXPORTER_OTLP_ENDPOINT")]
    [InlineData(false, "OTEL_EXPORTER_OTLP_ENDPOINT")]
    [InlineData(false, "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT")]
    public async Task An_explicit_exporter_never_receives_the_shared_Dashboard_header(bool configureFirst, string setting)
    {
        var builder = PublishBuilder();
        var shared = builder.AddCloudflareEnvironment().AddSharedDashboard("dashboard");
        var azure = builder.AddAzureContainerAppEnvironment("azure");
        var api = builder.AddContainer("api", "example")
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints()
            .WithComputeEnvironment(azure);
        const string destination = "https://external.example.com/";
        if (configureFirst) api.WithEnvironment(setting, destination);
        api.WithSharedDashboard(shared);
        if (!configureFirst) api.WithEnvironment(setting, destination);

        await using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, model), TestContext.Current.CancellationToken);
        var variables = await EnvironmentAsync(builder, api.Resource);
        Assert.Equal(destination, variables[setting]);
        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_HEADERS", variables.Keys);
    }

    [Fact]
    public async Task Local_run_keeps_the_local_exporter_configuration()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var shared = builder.AddCloudflareEnvironment().AddSharedDashboard("dashboard");
        var azure = builder.AddAzureContainerAppEnvironment("azure");
        var api = builder.AddContainer("api", "example")
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints()
            .WithComputeEnvironment(azure)
            .WithSharedDashboard(shared, healthPath: "/health");

        var variables = await EnvironmentAsync(builder, api.Resource);
        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_ENDPOINT", variables.Keys);
        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_HEADERS", variables.Keys);
        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_PROTOCOL", variables.Keys);
        Assert.DoesNotContain("OTEL_SERVICE_NAME", variables.Keys);
    }

    [Fact]
    public void A_disabled_Dashboard_cannot_be_shared()
    {
        var builder = PublishBuilder();
        var cf = builder.AddCloudflareEnvironment().WithDashboard(false);
        Assert.Throws<InvalidOperationException>(() => cf.AddSharedDashboard("dashboard"));
    }

    [Fact]
    public void One_Cloudflare_environment_cannot_own_two_shared_Dashboards()
    {
        var builder = PublishBuilder();
        var cf = builder.AddCloudflareEnvironment();
        cf.AddSharedDashboard("first");
        Assert.Throws<InvalidOperationException>(() => cf.AddSharedDashboard("second"));
    }

    [Fact]
    public void An_API_cannot_enroll_in_two_Dashboards()
    {
        var builder = PublishBuilder();
        var first = builder.AddCloudflareEnvironment("east").AddSharedDashboard("first");
        var second = builder.AddCloudflareEnvironment("west").AddSharedDashboard("second");
        var azure = builder.AddAzureContainerAppEnvironment("azure");
        var api = builder.AddContainer("api", "example")
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints()
            .WithComputeEnvironment(azure)
            .WithSharedDashboard(first, healthPath: "/health");

        Assert.Throws<InvalidOperationException>(() => api.WithSharedDashboard(second, healthPath: "/health"));
    }

    [Theory]
    [InlineData("https://example.com/health")]
    [InlineData("//example.com/health")]
    [InlineData("/health?access=private-value")]
    [InlineData("/health/../status")]
    public void Health_checks_reject_hosts_queries_and_path_traversal(string path)
    {
        var builder = PublishBuilder();
        var shared = builder.AddCloudflareEnvironment().AddSharedDashboard("dashboard");
        var azure = builder.AddAzureContainerAppEnvironment("azure");
        var api = builder.AddContainer("api", "example")
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints()
            .WithComputeEnvironment(azure);

        var error = Assert.ThrowsAny<ArgumentException>(() => api.WithSharedDashboard(shared, healthPath: path));
        Assert.DoesNotContain("private-value", error.Message);
    }

    private static IDistributedApplicationBuilder PublishBuilder() =>
        DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", "."]);

    private static Task<DashboardInventory> BuildAsync(
        IDistributedApplicationBuilder builder, IResourceBuilder<CloudflareEnvironmentResource> cf) =>
        DashboardInventoryBuilder.BuildAsync("hybrid", "test", cf.Resource,
            new DistributedApplicationModel(builder.Resources), builder.ExecutionContext, TestContext.Current.CancellationToken);

    private static async Task<IDictionary<string, object>> EnvironmentAsync(IDistributedApplicationBuilder builder, IResource resource)
    {
        var context = new EnvironmentCallbackContext(builder.ExecutionContext, resource,
            cancellationToken: TestContext.Current.CancellationToken);
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await annotation.Callback(context);
        return context.EnvironmentVariables;
    }
}
