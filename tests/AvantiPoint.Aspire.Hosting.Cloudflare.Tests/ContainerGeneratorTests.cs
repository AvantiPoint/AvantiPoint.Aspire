using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Hosting.Cloudflare;
using AvantiPoint.Aspire.Hosting.Cloudflare.D1;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing.Generators;
using AvantiPoint.Aspire.Hosting.Cloudflare.R2;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests;

public class ContainerGeneratorTests
{
    [Theory]
    [InlineData("api", "api")]
    [InlineData("My.Api", "my-api")]
    [InlineData("Orders_Service", "orders-service")]
    public void WorkerName_Is_Cloudflare_Valid(string input, string expected)
        => Assert.Equal(expected, CloudflareNaming.WorkerName(input));

    [Theory]
    [InlineData("api", "ApiContainer")]
    [InlineData("my-api", "MyApiContainer")]
    [InlineData("orders.service", "OrdersServiceContainer")]
    public void ClassName_Is_Valid_Identifier(string input, string expected)
        => Assert.Equal(expected, CloudflareNaming.ClassName(input));

    [Fact]
    public void BindingName_Is_Upper_Snake()
        => Assert.Equal("MY_API_CONTAINER", CloudflareNaming.BindingName("MyApiContainer"));

    [Fact]
    public void Dockerfile_Targets_Amd64_And_Runs_The_Assembly()
    {
        var dockerfile = DockerfileGenerator.Generate("CloudflarePlayground.Api", 8080);

        Assert.Contains("--platform=linux/amd64", dockerfile);
        Assert.Contains("mcr.microsoft.com/dotnet/aspnet:10.0", dockerfile);
        Assert.Contains("ASPNETCORE_URLS=http://+:8080", dockerfile);
        Assert.Contains("EXPOSE 8080", dockerfile);
        Assert.Contains("""ENTRYPOINT ["dotnet", "CloudflarePlayground.Api.dll"]""", dockerfile);
    }

    [Fact]
    public void Worker_Extends_Container_And_Forwards()
    {
        var worker = WorkerShimGenerator.GenerateWorker("ApiContainer", "API_CONTAINER", 8080, "10m", new([], false));

        Assert.Contains("""import { Container, getContainer } from "@cloudflare/containers";""", worker);
        Assert.Contains("export class ApiContainer extends Container", worker);
        Assert.Contains("defaultPort = 8080;", worker);
        Assert.Contains("""sleepAfter = "10m";""", worker);
        Assert.Contains("for (const name of [])", worker);
        Assert.DoesNotContain("ASPNETCORE_FORWARDEDHEADERS_ENABLED", worker);
        Assert.Contains("getContainer(env.API_CONTAINER).fetch(request)", worker);
    }

    [Fact]
    public async Task Worker_Uses_Runtime_Binding_Names_Without_Resolving_Or_Embedding_Values()
    {
        const string secretMarker = "synthetic-secret-must-never-appear-in-worker";
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var deferred = new RejectResolution();
        var api = builder.AddResource(new ProjectResource("api"))
            .WithEnvironment("MY_SETTING", secretMarker)
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["ConnectionStrings__uploads"] = deferred;
                context.EnvironmentVariables["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4317";
                context.EnvironmentVariables["services__api__http__0"] = "http://localhost:5000";
                context.EnvironmentVariables["ASPNETCORE_URLS"] = "http://localhost:5000";
            });

        var publish = new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish);
        var bindings = await ContainerEnvironment.CollectBindingNamesAsync(api.Resource, publish, TestContext.Current.CancellationToken);
        var worker = WorkerShimGenerator.GenerateWorker("ApiContainer", "API_CONTAINER", 8080, "10m", bindings);

        Assert.Equal(new[] { "ConnectionStrings__uploads", "MY_SETTING" }, bindings.Names);
        Assert.False(deferred.WasResolved);
        Assert.Contains("ConnectionStrings__uploads", worker);
        Assert.Contains("MY_SETTING", worker);
        Assert.Contains("const value = env[name]", worker);
        Assert.Contains("Missing Cloudflare container runtime binding", worker);
        Assert.DoesNotContain(secretMarker, worker);
        Assert.DoesNotContain("http://localhost", worker);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Published_Project_Requires_Only_Application_Bindings(bool disableForwardedHeaders)
    {
        var directory = Directory.CreateTempSubdirectory("cloudflare-project-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var path = Path.Combine(directory.FullName, "Api.csproj");
            await File.WriteAllTextAsync(path, """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """, ct);
            var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", directory.FullName]);
            builder.AddCloudflareEnvironment();
            var uploads = builder.AddR2Bucket("uploads");
            var catalog = builder.AddD1Database("catalog");
            var api = builder.AddDotnetProject("api", path)
                .WithHttpEndpoint()
                .WithReference(uploads)
                .WithReference(catalog)
                .WithEnvironment("FEATURE_FLAG", "local-only-value")
                .PublishAsCloudflareContainer();
            if (disableForwardedHeaders)
            {
                api.DisableForwardedHeaders();
            }

            var bindings = await ContainerEnvironment.CollectBindingNamesAsync(api.Resource, builder.ExecutionContext, ct);
            var worker = WorkerShimGenerator.GenerateWorker("ApiContainer", "API_CONTAINER", 8080, "10m", bindings);

            Assert.Equal(new[] { "ConnectionStrings__catalog", "ConnectionStrings__uploads", "FEATURE_FLAG" }, bindings.Names);
            Assert.Equal(!disableForwardedHeaders, bindings.EnableForwardedHeaders);
            Assert.True(bindings.EnableInMemoryRetry);
            Assert.Contains("""values.OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY = "in_memory";""", worker);
            Assert.DoesNotContain("local-only-value", worker);
            Assert.DoesNotContain("r2.cloudflarestorage.com", worker);
            Assert.DoesNotContain("Provider=D1", worker);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Failing_Environment_Callback_Cannot_Leak_Values_Or_Create_An_Empty_Worker_Config()
    {
        const string secretMarker = "synthetic-secret-in-callback-exception";
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var api = builder.AddResource(new ProjectResource("api"))
            .WithEnvironment((Action<EnvironmentCallbackContext>)(_ => throw new InvalidOperationException(secretMarker)));
        var publish = new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ContainerEnvironment.CollectBindingNamesAsync(api.Resource, publish, TestContext.Current.CancellationToken));
        Assert.Contains("Could not discover runtime binding names", error.Message);
        Assert.DoesNotContain(secretMarker, error.ToString());
        Assert.Null(error.InnerException);
    }

    private sealed class RejectResolution : IValueProvider
    {
        public bool WasResolved { get; private set; }

        public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default)
        {
            WasResolved = true;
            throw new InvalidOperationException("Binding discovery must never resolve a deferred secret.");
        }
    }

    [Fact]
    public void PackageJson_References_Containers_Package()
        => Assert.Contains("@cloudflare/containers", WorkerShimGenerator.GeneratePackageJson("api"));

    [Fact]
    public void Wrangler_Config_Is_Valid_Json_With_Container_Wiring()
    {
        var annotation = NewAnnotation(instanceType: null);
        var json = WranglerContainerConfigGenerator.Generate(annotation);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("api", root.GetProperty("name").GetString());
        Assert.Equal("worker.js", root.GetProperty("main").GetString());
        Assert.True(root.GetProperty("keep_vars").GetBoolean());
        Assert.False(root.TryGetProperty("vars", out _));

        var container = root.GetProperty("containers")[0];
        Assert.Equal("ApiContainer", container.GetProperty("class_name").GetString());
        Assert.Equal("./Dockerfile", container.GetProperty("image").GetString());
        Assert.Equal(3, container.GetProperty("max_instances").GetInt32());
        Assert.False(container.TryGetProperty("instance_type", out _));

        var binding = root.GetProperty("durable_objects").GetProperty("bindings")[0];
        Assert.Equal("API_CONTAINER", binding.GetProperty("name").GetString());
        Assert.Equal("ApiContainer", binding.GetProperty("class_name").GetString());

        var migration = root.GetProperty("migrations")[0];
        Assert.Equal("v1", migration.GetProperty("tag").GetString());
        Assert.Equal("ApiContainer", migration.GetProperty("new_sqlite_classes")[0].GetString());
    }

    [Fact]
    public void Wrangler_Config_Includes_Instance_Type_When_Set()
    {
        var json = WranglerContainerConfigGenerator.Generate(NewAnnotation(instanceType: "standard"));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("standard", doc.RootElement.GetProperty("containers")[0].GetProperty("instance_type").GetString());
    }

    private static CloudflareContainerAnnotation NewAnnotation(string? instanceType)
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var env = builder.AddCloudflareEnvironment().Resource;
        return new CloudflareContainerAnnotation(env)
        {
            WorkerName = "api",
            ClassName = "ApiContainer",
            BindingName = "API_CONTAINER",
            Port = 8080,
            MaxInstances = 3,
            InstanceType = instanceType,
            SleepAfter = "10m",
            CompatibilityDate = "2025-06-01",
        };
    }
}
