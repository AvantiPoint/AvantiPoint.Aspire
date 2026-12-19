using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare;
using AvantiPoint.Aspire.Hosting.Cloudflare.Pages;

var builder = DistributedApplication.CreateBuilder(args);
var deploying = builder.ExecutionContext.IsPublishMode;
var project = builder.Configuration["PagesProject"] ?? (deploying
    ? throw new InvalidOperationException("Set PagesProject to a unique Cloudflare Pages project name.")
    : "hybrid-local");
if (!System.Text.RegularExpressions.Regex.IsMatch(project, @"\A[a-z0-9](?:[a-z0-9-]{0,56}[a-z0-9])?\z"))
{
    throw new InvalidOperationException("Use 1-58 lowercase letters, digits or interior hyphens for PagesProject.");
}

var azure = builder.AddAzureContainerAppEnvironment("azure");
var cloudflare = builder.AddCloudflareEnvironment("cloudflare").WithDashboard(false);

var api = builder.AddDotnetProject("api", "../Hybrid.Api/Hybrid.Api.csproj",
        options => options.ExcludeLaunchProfile = true)
    .WithHttpEndpoint(port: deploying ? null : 5278)
    .WithExternalHttpEndpoints()
    .WithComputeEnvironment(azure)
    .PublishAsAzureContainerApp((_, app) => app.Template.Scale.MinReplicas = 0)
    .WithEnvironment("SITE_ORIGIN", deploying ? $"https://{project}.pages.dev" : "http://localhost:4321")
    .WithEnvironment("API_REGION", deploying ? builder.Configuration["Azure:Location"] ?? "Azure" : "Local");

var site = builder.AddJavaScriptApp("site", "../Hybrid.Web", "dev")
    .WithComputeEnvironment(cloudflare)
    .ExcludeFromManifest()
    .PublishAsCloudflarePages(cloudflare, options =>
    {
        options.ProjectName = project;
        options.Branch = "master";
        options.BuildOnDeploy = true;
    });

if (deploying)
{
    // The public hostname is an Azure deployment output. Astro needs it when generating static assets.
    var url = azure.Resource.GetEndpointPropertyExpression(api.GetEndpoint("http").Property(EndpointProperty.Url));
    site.WithEnvironment("PUBLIC_API_URL", url);
    builder.Pipeline.AddPipelineConfiguration(context =>
    {
        var deployments = context.GetSteps(WellKnownPipelineTags.DeployCompute);
        context.Steps.Where(step => step.Name == $"cloudflare-deploy-{cloudflare.Resource.Name}")
            .DependsOn(deployments);
        return Task.CompletedTask;
    });
}
else
{
    site.WithHttpEndpoint(port: 4321, isProxied: false)
        .WithEnvironment("PUBLIC_API_URL", api.GetEndpoint("http"))
        .WaitFor(api);
}

builder.Build().Run();
