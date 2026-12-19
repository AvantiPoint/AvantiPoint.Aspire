using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests;

public class ContainerPublishingTests
{
    [Fact(Timeout = 300_000)]
    public async Task Dotnet_project_publishes_a_bundle_with_runtime_bindings()
    {
        var ct = TestContext.Current.CancellationToken;
        var wrangler = new WranglerCli(NullLogger<WranglerCli>.Instance);
        Assert.SkipWhen(await wrangler.GetVersionAsync(ct) is null, "Wrangler is required to bundle a container Worker.");

        var directory = Directory.CreateTempSubdirectory("aspire-container-");
        try
        {
            var project = Path.Combine(directory.FullName, "Probe.csproj");
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """, ct);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Program.cs"), """
                var app = WebApplication.CreateBuilder(args).Build();
                app.MapGet("/", () => app.Configuration["FEATURE_FLAG"]);
                app.Run();
                """, ct);

            var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", directory.FullName]);
            var environment = builder.AddCloudflareEnvironment().WithDashboard(false);
            var setting = builder.AddParameter("setting", () => "private-build-value", secret: true);
            builder.AddDotnetProject("probe", project)
                .WithHttpEndpoint()
                .WithEnvironment("FEATURE_FLAG", setting)
                .PublishAsCloudflareContainer();
            await using var app = builder.Build();

            // Generate the same artifacts as aspire publish without calling Cloudflare's token validation or deploy steps.
            var pipeline = new PipelineContext(new DistributedApplicationModel(builder.Resources), builder.ExecutionContext,
                app.Services, NullLogger.Instance, ct);
            var publish = CloudflarePipelineSteps.CreateSteps(environment.Resource)
                .Single(step => step.Name == CloudflarePipelineSteps.PublishStepName(environment.Resource));
            await publish.Action(new PipelineStepContext { PipelineContext = pipeline, ReportingStep = null! });

            var output = Path.Combine(directory.FullName, "obj", "cloudflare");
            Assert.True(File.Exists(Path.Combine(output, "app", "Probe.dll")));
            var worker = await File.ReadAllTextAsync(Path.Combine(output, "worker.js"), ct);
            Assert.Contains("FEATURE_FLAG", worker);
            Assert.DoesNotContain("private-build-value", worker);
            var result = await CliRunner.RunAsync("wrangler", ["deploy", "--dry-run", "--outdir", "bundle"],
                output, cancellationToken: ct);
            Assert.True(result.Success, result.StandardOutput + result.StandardError);
            var bundle = await File.ReadAllTextAsync(Path.Combine(output, "bundle", "worker.js"), ct);
            Assert.Contains("FEATURE_FLAG", bundle);
            Assert.DoesNotContain("private-build-value", bundle);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
