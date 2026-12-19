# Cloudflare TypeScript AppHost

This sample uses the official Aspire 17.0.2 TypeScript AppHost toolchain. The CLI generates `.aspire/modules/aspire.mts` from the same .NET hosting integrations used by C# AppHosts; these are not JavaScript client libraries or a replacement orchestration implementation.

Install the Aspire 17.0.2 CLI, the .NET 10 SDK and Node.js 24. Run these commands in this directory.

```sh
npm ci
aspire restore
npm run check
aspire run
```

The regular sample runs D1, KV, Queues and Vectorize emulators without Cloudflare credentials or Docker. The config references local `.csproj` files for development; an installed consumer should replace those paths with its AvantiPoint NuGet package versions. Keep `sdk.version` aligned with the Aspire dependencies used by those packages. The generated SDK and CLI-generated `tsconfig.apphost.json` are not committed.

## Dashboard

The AppHost configures the Cloudflare dashboard with an async callback. The dashboard deploys by default. For hosted deployments, set `CLOUDFLARE_ACCOUNT_ID`, `CLOUDFLARE_API_TOKEN` and a separate read-only `CLOUDFLARE_DASHBOARD_READ_TOKEN`. Review [Dashboard permissions](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/api-tokens/#dashboard-permissions) and select [an explicit audience for CI](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/deployment/#ci-deployments). Local development continues to use the Aspire dashboard.

```ts
const cloudflare = await builder.addCloudflareEnvironment();
await cloudflare.configureDashboard(async options => {
    await options.applicationName.set('cloudflare-typescript');
    await options.environmentName.set('demo');
});
```

The deployed Dashboard follows the AppHost SDK version by default. For a deployment without the Dashboard, replace the callback with `await cloudflare.withDashboard({ enabled: false });`. The Worker/R2 publishing fixture uses this option to limit the resources it deploys.

### Share the Dashboard with Azure Container Apps

The sample's `aspire.config.json` includes `Aspire.Hosting.Azure.AppContainers` and `AvantiPoint.Aspire.Hosting.Cloudflare.Azure`. To enroll the [hybrid sample's .NET 11 API](../hybrid/README.md), add these lines after configuring `cloudflare` and before building the AppHost.

```ts
const dashboard = await cloudflare.addSharedDashboard('shared-dashboard');
const azure = await builder.addAzureContainerAppEnvironment('azure');
await builder.addDotnetProject('azure-api', '../hybrid/Hybrid.Api/Hybrid.Api.csproj', {
    excludeLaunchProfile: true
})
    .withHttpEndpoint({ name: 'http' })
    .withExternalHttpEndpoints()
    .withComputeEnvironment(azure)
    .withEnvironment('SITE_ORIGIN', 'https://example.pages.dev')
    .withSharedDashboard(dashboard, { healthPath: '/health' });
```

Replace the example site origin with your actual site. Use the same Dashboard reference for every Azure app you want to enroll. Deployment disables the Azure-managed Dashboard for the entire Container Apps environment. The enrolled APIs send OpenTelemetry to the protected Cloudflare receiver. The optional health check requires a public endpoint. Local development keeps Aspire's local Dashboard.

## APIs and overloads

The builder exposes `addCloudflareEnvironment`, `addCloudflareWorker`, `addCloudflareAI`, `addD1Database`, `addKvNamespace`, `addQueue`, `addR2Bucket`, `addVectorizeIndex`, and `addDeploymentParameter`. Environment-scoped overloads use an `InEnvironment` suffix, for example `cloudflare.addD1DatabaseInEnvironment('database')`.

Use `Aspire.Hosting.Dotnet` and `addDotnetProject` to register a .NET service by path. The example below declares its HTTP endpoint explicitly so a local launch profile cannot add a second one.

```ts
const api = await builder.addDotnetProject('api', '../playground/CloudflarePlayground.Api/CloudflarePlayground.Api.csproj', {
    excludeLaunchProfile: true
});
await api.withHttpEndpoint({ name: 'http' });
await api.publishAsCloudflareContainerInEnvironment(cloudflare);
```

Container and Pages publishing use `publishAsCloudflareContainer` and `publishAsCloudflarePages`, or their `InEnvironment` variants. The generated APIs accept a `configure` option with an async callback. Options properties use async accessors.

```ts
await app.publishAsCloudflarePagesInEnvironment(cloudflare, {
    configure: async options => {
        await options.outputDirectory.set('dist');
        await options.branch.set('master');
    }
});
```

Custom domains have separate `withCustomDomain`, `withCustomDomainParameters`, `withCustomDomainHostnameParameter`, and `withCustomDomainZoneParameter` methods. Hyperdrive has `publishAsHyperdrive`, `publishAsHyperdriveWithParameter`, and `publishAsHyperdriveWithConnectionSource`. The C# overloads retain their existing names and behavior.

The `ParameterDefault` overload of `AddDeploymentParameter` remains a C# API; TypeScript can use the exported no-default overload and ordinary Aspire parameter APIs. These hosting exports do not expose the .NET service-client registration APIs to JavaScript applications. Hosting a TypeScript frontend from a C# AppHost remains supported through `Aspire.Hosting.JavaScript` and requires no TypeScript AppHost.

## Model-only interop validation

`validate.mts` exercises resource identity, shared Dashboard enrollment, builder/environment overloads, references, Vectorize enums, PostgreSQL/Hyperdrive and Worker/Pages/AI/Container options callbacks across the real TypeScript-to-.NET connection. It also evaluates an environment callback through Aspire's execution-configuration builder, without starting that resource. It exits before building, starting, provisioning or deploying the application model. Set a process-local flag when invoking the CLI.

```sh
CLOUDFLARE_INTEROP_TEST=1 aspire run --non-interactive
```

In PowerShell:

```powershell
$env:CLOUDFLARE_INTEROP_TEST = '1'
aspire run --non-interactive
Remove-Item Env:CLOUDFLARE_INTEROP_TEST
```

The assertions require neither cloud credentials nor Docker. Aspire records the `TypeScript interop passed` message in its CLI log; if the CLI remains at `Connecting to AppHost` after that message, press Ctrl+C to stop it. The .NET test suite also checks capability-id uniqueness, exported resource types and the background dispatch needed by synchronous C# configuration callbacks that re-enter the remote host.

Official references: [Aspire 17.0 release](https://github.com/microsoft/aspire/releases/tag/v17.0.2), [TypeScript AppHost example](https://github.com/microsoft/aspire/tree/v17.0.2/playground/TypeScriptAppHost), [export attribute](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting/Ats/AspireExportAttribute.cs), and [remote-host protocol](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting.RemoteHost/README.md).
