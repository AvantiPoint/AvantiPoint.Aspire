# AvantiPoint.Aspire.Hosting.Cloudflare.Azure

View Azure Container Apps and Cloudflare resources from the same AppHost in one Aspire Dashboard. The Dashboard runs on Cloudflare behind Cloudflare Access. Local `aspire run` uses Aspire's regular Dashboard.

## Connect a web API

Add `AvantiPoint.Aspire.Hosting.Cloudflare.Azure` to an Aspire 17 AppHost with `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`. The package references the Cloudflare and Azure Container Apps hosting integrations. The example assumes an ASP.NET Core API with an OTLP exporter enabled through Aspire Service Defaults and a public `/health` route.

```csharp
using Aspire.Hosting;
using AvantiPoint.Aspire.Hosting.Cloudflare;
using AvantiPoint.Aspire.Hosting.Cloudflare.Azure;

var builder = DistributedApplication.CreateBuilder(args);
var azure = builder.AddAzureContainerAppEnvironment("azure");
var cloudflare = builder.AddCloudflareEnvironment("cloudflare");
var dashboard = cloudflare.AddSharedDashboard("shared-dashboard");

builder.AddDotnetProject("api", "../Api/Api.csproj",
        options => options.ExcludeLaunchProfile = true)
    .WithHttpEndpoint()
    .WithExternalHttpEndpoints()
    .WithComputeEnvironment(azure)
    .WithSharedDashboard(dashboard, healthPath: "/health");

builder.Build().Run();
```

Create the shared resource once per Cloudflare environment. Call `WithSharedDashboard` after `WithComputeEnvironment` for each Azure app to include. Keep the Cloudflare Dashboard enabled. Enrollment disables the managed Azure Dashboard for the **whole Container Apps environment** during deployment. Review the Cloudflare Access audience before enrolling apps.

## Deploy and inspect

1. Configure [Azure deployment](https://aspire.dev/deployment/azure/) and the [Cloudflare Dashboard prerequisites](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/deployment/#before-you-start). Use separate Cloudflare deployment and [read-only runtime credentials](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/api-tokens/#dashboard-permissions). For CI, set an explicit Access policy.
2. Run `aspire deploy`. Open the **Cloudflare Dashboard** URL from the deployment output and sign in. Find the API under its Azure environment in **Resources**.
3. Call the API. Inspect **Structured logs**, **Traces** and **Metrics** for `api`. The integration supplies the OTLP/HTTP protobuf endpoint, service identity and a secure Azure parameter for the authorization header. Explicit exporter settings take precedence by default. Keep deployment state private.

The Resource Service uses the Azure ingress URL and optional HTTPS health checks. It needs no Azure management credentials. Omit `healthPath` if you want the app to idle or have no public health route. Polling can keep replicas running and incur charges. If the external endpoint has a name other than `http`, pass `endpointName`. Azure replica counts, lifecycle commands and console streams are unavailable.

The [hybrid sample](https://github.com/AvantiPoint/AvantiPoint.Aspire/tree/master/samples/hybrid) includes a .NET 11 API, an Astro site on Cloudflare Pages, a Worker, cross-provider request correlation and cleanup instructions.
