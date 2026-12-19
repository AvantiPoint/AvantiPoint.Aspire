using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using System.Text;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Pages.Publishing;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Pages.Tests;

public class PagesBuildEnvironmentTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Build_resolves_environment_once_in_selected_phase_before_upload_unless_skipped(bool buildOnDeploy, bool skipBuild)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("aspire-pages-");
        try
        {
            var output = Path.Combine(directory.FullName, "result.txt");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "build.cjs"),
                "require('node:fs').appendFileSync('result.txt', process.env.PUBLIC_API_URL);", cancellationToken);
            if (skipBuild)
            {
                await File.WriteAllTextAsync(output, "prebuilt", cancellationToken);
            }

            var apiUrl = new StringBuilder("https://publish.example.com");
            using var services = new ServiceCollection().AddSingleton(apiUrl).BuildServiceProvider();
            var builder = DistributedApplication.CreateBuilder([]);
            var environment = builder.AddCloudflareEnvironment();
            var resolutions = 0;
            var web = builder.AddViteApp("web", directory.FullName)
                .WithEnvironment(context =>
                {
                    resolutions++;
                    context.EnvironmentVariables["PUBLIC_API_URL"] = new ServiceBuildValue();
                })
                .PublishAsCloudflarePages(environment, options =>
                {
                    options.BuildCommand = "node build.cjs";
                    options.BuildOnDeploy = buildOnDeploy;
                    options.SkipBuild = skipBuild;
                });

            var wrangler = Substitute.For<IWranglerCli>();
            var expected = skipBuild ? "prebuilt" : buildOnDeploy ? "https://deployed.example.com" : apiUrl.ToString();
            var commands = new List<string>();
            wrangler.RunAsync(default!, cancellationToken: cancellationToken).ReturnsForAnyArgs(call =>
            {
                // Both project creation and upload must see the final output.
                Assert.Equal(expected, File.ReadAllText(output));
                commands.Add(string.Join(" ", call.Arg<IReadOnlyList<string>>().Take(3)));
                return new CliResult { ExitCode = 0, StandardError = "", StandardOutput = "" };
            });
            var target = new PagesPublishTarget(NullLogger<PagesPublishTarget>.Instance, wrangler);
            var publish = CreateContext(environment.Resource, services);
            await target.GenerateArtifactsAsync(publish, web.Resource, cancellationToken);
            Assert.Equal(skipBuild || buildOnDeploy ? 0 : 1, resolutions);

            apiUrl.Clear().Append("https://deployed.example.com");
            await target.DeployAsync(CreateDeployContext(publish), web.Resource, cancellationToken);

            Assert.Equal(skipBuild ? 0 : 1, resolutions);
            Assert.Equal(["pages project create", "pages deploy dist"], commands);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Failed_deferred_build_stops_before_creating_a_project_or_uploading_stale_output()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var environment = builder.AddCloudflareEnvironment();
        var web = builder.AddViteApp("web", AppContext.BaseDirectory)
            .PublishAsCloudflarePages(environment, options =>
            {
                options.BuildCommand = "node --invalid-pages-build-flag";
                options.BuildOnDeploy = true;
            });
        using var services = new ServiceCollection().BuildServiceProvider();
        var wrangler = Substitute.For<IWranglerCli>();
        var target = new PagesPublishTarget(NullLogger<PagesPublishTarget>.Instance, wrangler);
        var context = CreateDeployContext(CreateContext(environment.Resource, services));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            target.DeployAsync(context, web.Resource, TestContext.Current.CancellationToken));

        Assert.Contains("failed for 'web'", error.Message);
        Assert.Empty(wrangler.ReceivedCalls());
    }

    [Fact]
    public async Task Build_process_receives_publish_values_and_production_endpoint()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"aspire-pages-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "build.cjs"),
                "require('node:fs').writeFileSync('result.txt', [process.env.VITE_API_URL, process.env.BUILD_MODE, process.env.BUILD_TOKEN, process.env.BUILD_JSON, process.env.BUILD_ENCODED_JSON, process.env.BUILD_SERVICE, process.env.BUILD_PROVIDER].join('\\n'));", TestContext.Current.CancellationToken);
            var builder = DistributedApplication.CreateBuilder([]);
            var environment = builder.AddCloudflareEnvironment();
            var api = builder.AddResource(new ProjectResource("api"))
                .WithHttpEndpoint(name: "http")
                .PublishAsCloudflareContainer(environment)
                .WithCustomDomain("api.example.com", "test-zone");
            var secret = builder.AddParameter("build-token", () => "test-only-secret", secret: true);
            var json = builder.AddParameter("build-json", () => "{\"key\":\"value\"}");
            using var services = new ServiceCollection().AddSingleton(new StringBuilder("from-services")).BuildServiceProvider();
            var web = builder.AddViteApp("web", directory)
                .WithEnvironment("VITE_API_URL", ReferenceExpression.Create($"{api.GetEndpoint("http")}/v1"))
                .WithEnvironment("BUILD_TOKEN", secret)
                .WithEnvironment("BUILD_JSON", ReferenceExpression.Create($"prefix:{json}"))
                .WithEnvironment("BUILD_ENCODED_JSON", ReferenceExpression.Create($"{json:uri}"))
                .WithEnvironment(context => context.EnvironmentVariables["BUILD_MODE"] = context.ExecutionContext.IsPublishMode ? "publish" : "run")
                .WithEnvironment(context => context.EnvironmentVariables["BUILD_SERVICE"] = context.ExecutionContext.Services.GetRequiredService<StringBuilder>().ToString())
                .WithEnvironment(context => context.EnvironmentVariables["BUILD_PROVIDER"] = new ServiceBuildValue())
                .PublishAsCloudflarePages(environment, options => options.BuildCommand = "node build.cjs");
            var logger = new RecordingLogger<PagesPublishTarget>();
            var target = new PagesPublishTarget(logger, Substitute.For<IWranglerCli>());
            var context = CreateContext(environment.Resource, services);
            await target.GenerateArtifactsAsync(context, web.Resource, TestContext.Current.CancellationToken);
            Assert.Equal(["https://api.example.com/v1", "publish", "test-only-secret", "prefix:{\"key\":\"value\"}", "%7B%22key%22%3A%22value%22%7D", "from-services", "from-services"], await File.ReadAllLinesAsync(Path.Combine(directory, "result.txt"), TestContext.Current.CancellationToken));
            Assert.DoesNotContain(logger.Messages, message => message.Contains("test-only-secret", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"config":{"enabled":true,"text":"a & b"}}""")]
    [InlineData("literal {0}, {{template}}, and {unmatched")]
    public async Task Reference_arguments_preserve_literal_braces_and_apply_uri_format_once(string value)
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var parameter = builder.AddParameter("build-value", () => value);
        var web = builder.AddViteApp("web", AppContext.BaseDirectory)
            .WithEnvironment("BUILD_VALUE", ReferenceExpression.Create($"raw={parameter}&encoded={parameter:uri}"));
        using var services = new ServiceCollection().BuildServiceProvider();

        var resolved = await PagesBuildEnvironment.ResolveAsync(web.Resource, services, NullLogger.Instance, TestContext.Current.CancellationToken);

        Assert.Equal($"raw={value}&encoded={Uri.EscapeDataString(value)}", resolved["BUILD_VALUE"]);
    }

    [Fact]
    public async Task Endpoint_without_production_hostname_fails_before_build()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var environment = builder.AddCloudflareEnvironment();
        var api = builder.AddResource(new ProjectResource("api")).WithHttpEndpoint(name: "http").PublishAsCloudflareContainer(environment);
        var web = builder.AddViteApp("web", AppContext.BaseDirectory).WithEnvironment("VITE_API_URL", api.GetEndpoint("http"));
        using var services = new ServiceCollection().BuildServiceProvider();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => PagesBuildEnvironment.ResolveAsync(web.Resource, services, NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Contains("requires a Cloudflare target with a custom domain", exception.Message);
    }

    private static CloudflareDeployContext CreateDeployContext(CloudflarePublishContext publish) => new()
    {
        Environment = publish.Environment,
        Step = publish.Step,
        AccountId = "test-account",
        ApiToken = "test-token",
    };

    private static CloudflarePublishContext CreateContext(CloudflareEnvironmentResource environment, IServiceProvider services)
    {
#pragma warning disable ASPIREPIPELINES001 // Exercise the same services-bearing context used by the publish pipeline.
        var pipeline = new PipelineContext(new DistributedApplicationModel([]), new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish), services, NullLogger.Instance, TestContext.Current.CancellationToken);
        return new CloudflarePublishContext
        {
            Environment = environment,
            Step = new PipelineStepContext { PipelineContext = pipeline, ReportingStep = null! },
        };
#pragma warning restore ASPIREPIPELINES001
    }
}
