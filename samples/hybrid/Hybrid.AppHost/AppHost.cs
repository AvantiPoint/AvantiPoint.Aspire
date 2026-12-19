using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Hosting.Cloudflare;
using AvantiPoint.Aspire.Hosting.Cloudflare.Azure;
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
var cloudflare = builder.AddCloudflareEnvironment("cloudflare").WithDashboard(options =>
{
    options.ApplicationName = project;
    options.EnvironmentName = "hybrid";
    if (builder.Configuration["DashboardEmail"] is { Length: > 0 } email)
    {
        options.AccessMode = CloudflareDashboardAccessMode.ExplicitUsers;
        options.AllowedEmails = email;
    }
});
var dashboard = cloudflare.AddSharedDashboard("shared-dashboard");

var api = builder.AddDotnetProject("api", "../Hybrid.Api/Hybrid.Api.csproj",
        options => options.ExcludeLaunchProfile = true)
    .WithHttpEndpoint(port: deploying ? null : 5278)
    .WithExternalHttpEndpoints()
    .WithComputeEnvironment(azure)
    .WithSharedDashboard(dashboard, healthPath: "/health")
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
    site.WithEnvironment("PUBLIC_API_URL", url).WithReferenceRelationship(api);
    HybridWorker.Add(cloudflare, project, url, api.Resource);
}
else
{
    site.WithHttpEndpoint(port: 4321, isProxied: false)
        .WithEnvironment("PUBLIC_API_URL", api.GetEndpoint("http"))
        .WaitFor(api);
}

builder.Build().Run();
