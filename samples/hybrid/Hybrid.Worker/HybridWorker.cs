using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare;

internal static class HybridWorker
{
    public static IResourceBuilder<CloudflareWorkerResource> Add(
        IResourceBuilder<CloudflareEnvironmentResource> cloudflare,
        string project, ReferenceExpression apiUrl, IResource api)
    {
        var builder = cloudflare.ApplicationBuilder;
        var name = $"{project}-edge";
        var directory = Path.Combine(builder.AppHostDirectory, "obj", "hybrid-worker", project);
        var config = Path.Combine(directory, "wrangler.json");

        // The Dashboard needs the deployed script name during publish, before Azure
        // has returned the Container App hostname. Keep each project's files separate.
        Directory.CreateDirectory(directory);
        File.Copy(Path.Combine(builder.AppHostDirectory, "..", "Hybrid.Worker", "index.mjs"),
            Path.Combine(directory, "index.mjs"), overwrite: true);
        File.WriteAllText(config, WranglerConfig(name, null));
        var worker = cloudflare.AddCloudflareWorker("edge", directory).WithReferenceRelationship(api);

        var configure = new PipelineStep
        {
            Name = "configure-hybrid-worker",
            Description = "Connect the Cloudflare probe to the deployed Azure API",
            Action = async context =>
            {
                var origin = await apiUrl.GetValueAsync(new ValueProviderContext
                {
                    ExecutionContext = context.ExecutionContext,
                    Caller = worker.Resource
                }, context.CancellationToken);
                if (origin is null || !Regex.IsMatch(origin, @"\Ahttps://[a-z0-9-]+(?:\.[a-z0-9-]+)+\.azurecontainerapps\.io/?\z"))
                    throw new InvalidOperationException("The probe requires a public Azure Container Apps HTTPS origin.");
                await File.WriteAllTextAsync(config, WranglerConfig(name, origin.TrimEnd('/')), context.CancellationToken);
            }
        };
        configure.RequiredBy($"cloudflare-deploy-{cloudflare.Resource.Name}");
        builder.Pipeline.AddStep(configure);
        builder.Pipeline.AddPipelineConfiguration(context =>
        {
            context.Steps.Where(step => step.Name == configure.Name)
                .DependsOn(context.GetSteps(WellKnownPipelineTags.DeployCompute));
            return Task.CompletedTask;
        });
        return worker;
    }

    private static string WranglerConfig(string name, string? origin) => JsonSerializer.Serialize(new
    {
        name,
        main = "index.mjs",
        compatibility_date = "2025-06-01",
        workers_dev = true,
        preview_urls = false,
        observability = new { enabled = true, traces = new { enabled = true } },
        vars = new { API_ORIGIN = origin ?? "" }
    });
}
