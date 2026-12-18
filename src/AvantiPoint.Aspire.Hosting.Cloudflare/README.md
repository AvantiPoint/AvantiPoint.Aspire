# AvantiPoint Aspire Hosting for Cloudflare

Use this package in a C# or TypeScript AppHost to deploy Workers, .NET Containers, custom domains and the Aspire Dashboard. Add the matching service packages for R2, D1, Pages and other Cloudflare services. The [quickstart](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/quickstart/) includes both AppHost languages and the package setup.

## Deploy an API

Use a .NET 10 AppHost with `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet` 17.0.2. Adjust the API path relative to the AppHost.

```csharp
using Aspire.Hosting;
using AvantiPoint.Aspire.Hosting.Cloudflare;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddCloudflareEnvironment();
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .PublishAsCloudflareContainer();
builder.Build().Run();
```

For TypeScript, include this package and `Aspire.Hosting.Dotnet` in `aspire.config.json`, then run `aspire restore`.

```typescript
import { createBuilder } from './.aspire/modules/aspire.mjs';

const builder = await createBuilder();
await builder.addCloudflareEnvironment();
await builder.addDotnetProject('api', '../Api/Api.csproj')
    .publishAsCloudflareContainer();
await builder.build().run();
```

Run `aspire run` locally. Configure production connection strings as [Worker secrets](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/guides/containers/#environment--configuration) before sending traffic to a deployed application.

## Hosted Dashboard

The Cloudflare environment includes a hosted Dashboard by default. Local development continues to use the standard Aspire Dashboard. Review [deployment requirements and costs](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/deployment/) before running `aspire deploy`.

- Prepare a Cloudflare account with Containers, Zero Trust, Docker and Wrangler. Set `CLOUDFLARE_ACCOUNT_ID` and `CLOUDFLARE_API_TOKEN` on the deployment host and provide a separate `CLOUDFLARE_DASHBOARD_READ_TOKEN` for live status. See [token permissions](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/api-tokens/#dashboard-permissions).
- By default only the deploying user can sign in. For CI, select `ExplicitUsers` with an email allowlist or deliberately permit `AccountMembers`.
- [Resource status and console logs](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/resources/) depend on Cloudflare API availability and permissions. Configure [OpenTelemetry](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/telemetry/) for structured logs, metrics and traces. In-memory data is lost on restart.
- Use `builder.AddCloudflareEnvironment().WithDashboard(false)` to skip Dashboard provisioning in C#. Disabling it leaves existing resources in place. Review [upgrades and cleanup](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/operations/) before renaming or destroying an environment.

[Documentation](https://avantipoint.github.io/AvantiPoint.Aspire/) · [Source and samples](https://github.com/AvantiPoint/AvantiPoint.Aspire) · [MIT license](https://github.com/AvantiPoint/AvantiPoint.Aspire/blob/master/LICENSE)
