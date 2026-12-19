using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.AI;
using AvantiPoint.Aspire.Hosting.Cloudflare.D1;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Hyperdrive;
using AvantiPoint.Aspire.Hosting.Cloudflare.KV;
using AvantiPoint.Aspire.Hosting.Cloudflare.Pages;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using AvantiPoint.Aspire.Hosting.Cloudflare.Queues;
using AvantiPoint.Aspire.Hosting.Cloudflare.R2;
using AvantiPoint.Aspire.Hosting.Cloudflare.Vectorize;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Model;

public class DashboardInventoryTests
{
    [Fact]
    public async Task Discovers_real_provider_names_and_references_without_publishing_secret_values()
    {
        var builder = CreateBuilder();
        var cloudflare = builder.AddCloudflareEnvironment();
        var token = builder.AddParameter("private", () => throw new InvalidOperationException("Never resolve secrets"), secret: true);
        var uploads = cloudflare.AddR2Bucket("uploads", "production-files");
        var database = cloudflare.AddD1Database("database", "app-data");
        cloudflare.AddKvNamespace("cache", "cache-namespace");
        cloudflare.AddQueue("queue", "jobs");
        cloudflare.AddVectorizeIndex("vectors", 384, indexName: "documents");
        cloudflare.AddCloudflareAI("ai");
        cloudflare.AddCloudflareAI("gateway", options => options.GatewayId = "inference");
        var drive = database.PublishAsHyperdrive("drive", token);

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "wrangler.jsonc"),
                """{"name":"actual-worker","vars":{"PASSWORD":"fixture-secret"}}""", TestContext.Current.CancellationToken);
            cloudflare.AddCloudflareWorker("worker", directory.FullName).WithHyperdrive(drive);
            var api = builder.AddResource(new ProjectResource("api"))
                .WithHttpEndpoint(name: "http")
                .WithEnvironment("PRIVATE_TOKEN", token)
                .WithEnvironment("CONFIG", "fixture-secret")
                .WithReference(uploads)
                .WaitFor(database)
                .PublishAsCloudflareContainer(options => options.WorkerName = "backend")
                .WithCustomDomain("api.example.com", "fixture-secret")
                .WithCustomDomain(token, "fixture-secret");
            builder.AddViteApp("web", directory.FullName)
                .WithEnvironment("VITE_API", api.GetEndpoint("http"))
                .PublishAsCloudflarePages(options => options.ProjectName = "frontend")
                .WithParentRelationship(uploads);

            var inventory = await BuildAsync(builder, cloudflare);
            var map = inventory.Resources.ToDictionary(r => r.Name);
            Assert.Equal(12, map.Count);
            Assert.Equal(("Container", "backend"), (map["api"].Type, map["api"].CloudflareId));
            Assert.Equal("backend-apicontainer", map["api"].Properties["containerApplication"]);
            Assert.Equal("api", map["api"].Properties["service.name"]);
            Assert.Equal("https://api.example.com", Assert.Single(map["api"].Endpoints).Value);
            Assert.Equal("http://localhost:8080", Assert.Single(map["api"].InternalEndpoints).Value);
            Assert.Equal(["database", "uploads"], map["api"].References);
            Assert.Contains("CONFIG", map["api"].EnvironmentVariableNames);
            Assert.Equal("uploads", map["web"].Parent);
            Assert.Contains("api", map["web"].References);
            Assert.Equal(("Pages", "frontend"), (map["web"].Type, map["web"].CloudflareId));
            Assert.Equal(("Worker", "actual-worker"), (map["worker"].Type, map["worker"].CloudflareId));
            Assert.Equal("actual-worker", map["worker"].Properties["service.name"]);
            Assert.Contains("drive", map["worker"].References);
            Assert.Equal(("Hyperdrive", "drive"), (map["drive"].Type, map["drive"].CloudflareId));
            Assert.Equal(("D1", "app-data"), (map["database"].Type, map["database"].CloudflareId));
            Assert.Equal(("R2", "production-files"), (map["uploads"].Type, map["uploads"].CloudflareId));
            Assert.Equal(("KV", "cache-namespace"), (map["cache"].Type, map["cache"].CloudflareId));
            Assert.Equal(("Queue", "jobs"), (map["queue"].Type, map["queue"].CloudflareId));
            Assert.Equal(("Vectorize", "documents"), (map["vectors"].Type, map["vectors"].CloudflareId));
            Assert.Equal("WorkersAI", map["ai"].Type);
            Assert.Equal(("AIGateway", "inference"), (map["gateway"].Type, map["gateway"].CloudflareId));
            var json = JsonSerializer.Serialize(inventory, JsonSerializerOptions.Web);
            Assert.DoesNotContain("fixture-secret", json);
            Assert.DoesNotContain(directory.Name, json);
            Assert.DoesNotContain("cloudflare-api-token", json);
            Assert.DoesNotContain("r2-secret-access-key", json);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Isolates_deployments_and_rejects_unsafe_provider_names_and_domains()
    {
        var builder = CreateBuilder();
        var east = builder.AddCloudflareEnvironment("east");
        var west = builder.AddCloudflareEnvironment("west");
        var foreign = west.AddD1Database("foreign", "other-database");
        east.AddKvNamespace("cache", "https://user:pass@example.com/?token=hidden");
        builder.AddResource(new ProjectResource("seed")).ExcludeFromManifest();
        builder.AddResource(new ProjectResource("api"))
            .WithParentRelationship(foreign)
            .WaitFor(foreign)
            .PublishAsCloudflareContainer(east)
            .WithCustomDomain("user:pass@example.com", "zone")
            .WithCustomDomain("example.com/?token=hidden", "zone");

        var inventory = await BuildAsync(builder, east);
        Assert.Equal(["east", "api", "cache"], inventory.Resources.Select(r => r.Name));
        Assert.Empty(inventory.Resources[1].References);
        Assert.Equal("east", inventory.Resources[1].Parent);
        Assert.Empty(inventory.Resources[1].Endpoints);
        Assert.Null(inventory.Resources[2].CloudflareId);
        Assert.DoesNotContain("foreign", JsonSerializer.Serialize(inventory));
    }

    [Fact]
    public async Task Rejects_ambiguous_dashboard_telemetry_identities_before_deployment()
    {
        var builder = CreateBuilder();
        var cf = builder.AddCloudflareEnvironment();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "wrangler.jsonc"),
                """{"name":"api"}""", TestContext.Current.CancellationToken);
            cf.AddCloudflareWorker("edge", directory.FullName);
            builder.AddResource(new ProjectResource("api")).PublishAsCloudflareContainer();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BuildAsync(builder, cf));
            Assert.Contains("Wrangler Worker name", error.Message);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Callback_failure_does_not_disclose_input()
    {
        var builder = CreateBuilder();
        var cf = builder.AddCloudflareEnvironment();
        builder.AddResource(new ProjectResource("api"))
            .WithEnvironment((EnvironmentCallbackContext _) => { throw new InvalidOperationException("secret-in-message"); })
            .PublishAsCloudflareContainer();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BuildAsync(builder, cf));
        Assert.DoesNotContain("secret-in-message", error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Published_bindings_are_reused_and_restart_is_explicit(bool allowRestart)
    {
        var builder = CreateBuilder();
        var cf = builder.AddCloudflareEnvironment();
        var api = builder.AddResource(new ProjectResource("api"))
            .WithEnvironment((EnvironmentCallbackContext _) => { throw new InvalidOperationException("Do not run a published callback twice"); })
            .PublishAsCloudflareContainer();
        var target = api.Resource.Annotations.OfType<CloudflareContainerAnnotation>().Single();
        target.PublishedBindingNames = ["CONFIG", "https://token@example.com", "ghp_sensitive"];
        target.AllowsDashboardRestart = allowRestart;

        var inventory = await BuildAsync(builder, cf);
        var item = inventory.Resources.Single(r => r.Name == "api");
        Assert.Equal(["CONFIG"], item.EnvironmentVariableNames);
        if (allowRestart)
            Assert.Equal("true", item.Properties["allowsRestart"]);
        else
            Assert.DoesNotContain("allowsRestart", item.Properties.Keys);
    }

    [Fact]
    public async Task Published_container_keeps_callback_dependencies_without_resolving_or_replaying_them()
    {
        var builder = CreateBuilder();
        var cf = builder.AddCloudflareEnvironment("east");
        var other = builder.AddCloudflareEnvironment("west");
        var backend = builder.AddResource(new ProjectResource("backend")).WithHttpEndpoint(name: "http")
            .PublishAsCloudflareContainer(cf);
        var foreign = builder.AddResource(new ProjectResource("foreign")).WithHttpEndpoint(name: "http")
            .PublishAsCloudflareContainer(other);
        var secret = builder.AddParameter("private", () => throw new InvalidOperationException("Never resolve"), secret: true);
        var calls = 0;
        var api = builder.AddResource(new ProjectResource("api"))
            .WithEnvironment(context =>
            {
                calls++;
                var endpoint = backend.GetEndpoint("http");
                context.EnvironmentVariables["BACKEND"] = ReferenceExpression.Create($"{endpoint}/status");
                context.EnvironmentVariables["DUPLICATE"] = endpoint;
                context.EnvironmentVariables["EXTERNAL"] = foreign.GetEndpoint("http");
                context.EnvironmentVariables["SECRET"] = secret.Resource;
            })
            .PublishAsCloudflareContainer(cf);

        await ContainerEnvironment.CollectBindingNamesAsync(api.Resource, builder.ExecutionContext, TestContext.Current.CancellationToken);
        var inventory = await BuildAsync(builder, cf);
        var item = Assert.Single(inventory.Resources, entry => entry.Name == "api");
        Assert.Equal(1, calls);
        Assert.Equal(["backend"], item.References);
        Assert.Contains("BACKEND", item.EnvironmentVariableNames);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(inventory));
        Assert.DoesNotContain("foreign", JsonSerializer.Serialize(inventory));
    }

    private static IDistributedApplicationBuilder CreateBuilder() =>
        DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", "."]);

    private static Task<DashboardInventory> BuildAsync(
        IDistributedApplicationBuilder builder, IResourceBuilder<CloudflareEnvironmentResource> cf) =>
        DashboardInventoryBuilder.BuildAsync("shop", "production", cf.Resource,
            new DistributedApplicationModel(builder.Resources), builder.ExecutionContext, TestContext.Current.CancellationToken);
}
