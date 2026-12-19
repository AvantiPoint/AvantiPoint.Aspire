using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;
using AvantiPoint.Aspire.Hosting.Cloudflare.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard;

public class DashboardPipelineTests
{
    private const string Account = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task Dashboard_defaults_to_read_only_and_never_provisions_during_run()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var resource = builder.AddCloudflareEnvironment().Resource;
        Assert.True(resource.DashboardOptions.Enabled);
        Assert.Null(resource.DashboardOptions.Version);
        Assert.True(resource.DashboardOptions.AutomaticTelemetry);
        Assert.False(resource.DashboardOptions.AllowRestart);
        Assert.Equal(CloudflareDashboardAccessMode.DeployerOnly, resource.DashboardOptions.AccessMode);
        await using var app = builder.Build();
        await Publish(builder, resource, app.Services);
        Assert.Null(resource.Dashboard);
    }

    [Fact]
    public async Task Opting_out_skips_Dashboard_during_publish()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", "."]);
        var cf = builder.AddCloudflareEnvironment().WithDashboard(false);
        await using var app = builder.Build();
        await Publish(builder, cf.Resource, app.Services);
        Assert.Null(cf.Resource.Dashboard);
        Assert.False(cf.Resource.DashboardOptions.Enabled);
    }

    [Fact]
    public async Task Plans_are_isolated_stable_and_do_not_need_workers_dev_for_custom_domains()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", "."]);
        var cf = builder.AddCloudflareEnvironment().WithDashboard().WithDashboardDomain("inspect.example.org", "data.example.org");
        await using var app = builder.Build();
        using var http = new HttpClient();
        var client = new DashboardApiClient(http, "unused");
        var context = Context(builder, app.Services);
        var first = await DashboardPlanner.CreateAsync(cf.Resource, context, Account, client);
        var second = await DashboardPlanner.CreateAsync(cf.Resource, context, Account, client);
        Assert.Equal(first.WorkerName, second.WorkerName);
        Assert.Equal("inspect.example.org", first.BrowserEndpoint.Host);
        Assert.Equal("data.example.org", first.IngestionEndpoint.Host);
        cf.WithDashboard(o => o.EnvironmentName = "production");
        var next = await DashboardPlanner.CreateAsync(cf.Resource, context, Account, client);
        Assert.NotEqual(first.WorkerName, next.WorkerName);
        cf.WithDashboard(o => o.ForwardWorker = next.WorkerName);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DashboardPlanner.CreateAsync(cf.Resource, context, Account, client));
        cf.WithDashboard(o => o.ForwardWorker = "collector");
        cf.WithDashboard(o => o.ForwardUrl = "https://collector.example.org");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DashboardPlanner.CreateAsync(cf.Resource, context, Account, client));
        cf.WithDashboard(o => o.ForwardUrl = null);
        cf.WithDashboard(o =>
        {
            o.TelemetryEnabled = false;
            o.IngestionDomain = null;
        });
        var withoutTelemetry = await DashboardPlanner.CreateAsync(cf.Resource, context, Account, client);
        Assert.False(withoutTelemetry.TelemetryEnabled);
        cf.WithDashboard(o => o.IngestionDomain = "other.workers.dev");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DashboardPlanner.CreateAsync(cf.Resource, context, Account, client));
        cf.WithDashboard(o => o.IngestionDomain = o.Domain);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DashboardPlanner.CreateAsync(cf.Resource, context, Account, client));
    }

    [Fact]
    public async Task Published_assets_are_self_contained_and_never_embed_credentials()
    {
        var directory = Directory.CreateTempSubdirectory("avp-asset-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var plan = new DashboardDeployment
            {
                WorkerName = "aspire-probe", Directory = directory.FullName, AccountId = Account,
                BrowserEndpoint = new Uri("https://probe.example.org"), IngestionEndpoint = new Uri("https://otlp.example.org"),
                TelemetryEnabled = true, TelemetryToken = "private-otlp", CommandToken = "private-command"
            };
            var options = new CloudflareDashboardOptions { IdleSeconds = 0, AccessMode = CloudflareDashboardAccessMode.AccountMembers };
            await DashboardArtifacts.WriteContainerAsync(plan.Directory, "mcr.microsoft.com/aspire/dashboard:17.0.1",
                new DashboardInventory("test", "stage", []), ct);
            await DashboardArtifacts.WriteWorkersAsync(plan, options, null, ct);
            var file = Path.Combine(plan.Directory, "wrangler.jsonc");
            using var initial = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct));
            Assert.False(initial.RootElement.GetProperty("vars").TryGetProperty("ACCESS_EMAILS", out _));
            Assert.False(initial.RootElement.TryGetProperty("services", out _));
            options.ForwardWorker = "collector";
            var binding = new DashboardAccessBinding("app", "https://team.cloudflareaccess.com", "aud", []);
            Assert.Equal("[\"*\"]", DashboardCredentials.AccessEmails(binding, options.AccessMode));
            Assert.Equal("[]", DashboardCredentials.AccessEmails(binding, CloudflareDashboardAccessMode.ExplicitUsers));
            options.AccessMode = CloudflareDashboardAccessMode.ExplicitUsers;
            await DashboardArtifacts.WriteWorkersAsync(plan, options,
                new DashboardAccessBinding("app", "https://team.cloudflareaccess.com", "aud", ["private-user@example.org"]), ct);
            var config = await File.ReadAllTextAsync(file, ct);
            using var active = JsonDocument.Parse(config);
            var root = active.RootElement;
            Assert.Equal("aspire-probe", root.GetProperty("vars").GetProperty("CF_DASHBOARD_OWNER").GetString());
            Assert.DoesNotContain("private-user@example.org", config);
            var service = Assert.Single(root.GetProperty("services").EnumerateArray());
            Assert.Equal("FORWARD", service.GetProperty("binding").GetString());
            Assert.Equal("collector", service.GetProperty("service").GetString());
            Assert.False(root.GetProperty("preview_urls").GetBoolean());
            Assert.Single(root.GetProperty("triggers").GetProperty("crons").EnumerateArray());
            Assert.Equal(1, root.GetProperty("containers")[0].GetProperty("max_instances").GetInt32());
            Assert.True(File.Exists(Path.Combine(plan.Directory, "resource-service", "AvantiPoint.Aspire.Cloudflare.ResourceService.runtimeconfig.json")));
            Assert.True(File.Exists(Path.Combine(plan.IngestionDirectory, "worker.mjs")));
            foreach (var content in new[] { config, JsonSerializer.Serialize(plan), await File.ReadAllTextAsync(Path.Combine(plan.Directory, "worker.mjs"), ct) })
            {
                Assert.DoesNotContain("private-otlp", content);
                Assert.DoesNotContain("private-command", content);
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Separates_runtime_authority_and_scopes_automatic_keys_to_the_deployment()
    {
        var options = new CloudflareDashboardOptions();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var plan = new DashboardDeployment { WorkerName = "one", TelemetryEnabled = true };
        Assert.Throws<InvalidOperationException>(() => DashboardCredentials.Resolve(plan, options, config, "deployment"));
        config["CLOUDFLARE_DASHBOARD_READ_TOKEN"] = "deployment";
        Assert.Throws<InvalidOperationException>(() => DashboardCredentials.Resolve(plan, options, config, "deployment"));
        config["CLOUDFLARE_DASHBOARD_READ_TOKEN"] = "read-only";
        var first = DashboardCredentials.Resolve(plan, options, config, "deployment");
        var second = DashboardCredentials.Resolve(new DashboardDeployment { WorkerName = "two", TelemetryEnabled = true }, options, config, "deployment");
        Assert.NotEqual(first["OTLP_KEY"], second["OTLP_KEY"]);
        Assert.Equal(first["OTLP_KEY"], DashboardCredentials.Resolve(plan, options, config, "deployment")["OTLP_KEY"]);
        Assert.Empty(first["RESOURCE_COMMAND_TOKEN"]);
        Assert.DoesNotContain("deployment", first.Values);
        options.AllowRestart = true;
        Assert.Throws<InvalidOperationException>(() => DashboardCredentials.Resolve(plan, options, config, "deployment"));
    }

    private static Task Publish(IDistributedApplicationBuilder builder, CloudflareEnvironmentResource resource, IServiceProvider services)
        => CloudflarePipelineSteps.CreateSteps(resource).Single(s => s.Name == CloudflarePipelineSteps.PublishStepName(resource))
            .Action(Context(builder, services));

    private static PipelineStepContext Context(IDistributedApplicationBuilder builder, IServiceProvider services) => new()
    {
        ReportingStep = null!,
        PipelineContext = new PipelineContext(new DistributedApplicationModel(builder.Resources), builder.ExecutionContext,
            services, NullLogger.Instance, TestContext.Current.CancellationToken)
    };
}
