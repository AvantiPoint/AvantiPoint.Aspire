# One Aspire deployment to Azure and Cloudflare

[Hybrid.AppHost](Hybrid.AppHost/AppHost.cs) deploys a .NET 11 ASP.NET Core API to Azure Container Apps and a static Astro site to Cloudflare Pages. One Aspire Dashboard on Cloudflare shows both providers. Click **Refresh** in the site to see the API's runtime, configured region, timestamp and request ID. A separate Cloudflare Worker calls the API so you can match the same request in both services' logs.

## Run locally

Use the .NET 11 SDK, the .NET 10 runtime for the AppHost, Aspire CLI 17.0.2 and Node.js 24 with npm. Run these commands from `samples/hybrid` in PowerShell.

```powershell
npm ci --prefix Hybrid.Web
$hostPath = './Hybrid.AppHost/Hybrid.AppHost.csproj'
aspire run --apphost $hostPath
```

Open [the local site](http://localhost:4321). The API listens on [localhost:5278](http://localhost:5278/api/status). Use `node smoke.mjs` from a second terminal to check the connection. Local development needs no cloud credentials. The lockfile pins `css-what` under SVGO to address the parser advisories in version 7. Recheck this override when SVGO updates its own dependency. The sample has its own `Hybrid.slnx` so the library solution can still build with .NET 10.

## Deploy from one AppHost

Install Docker with Linux containers and Buildx, Azure CLI with Bicep and Wrangler 4 with `deploy --secrets-file` support on PATH. Sign in to Azure and select the intended subscription with `az account set --subscription <id>`. Confirm the account and tenant with `az account show`.

- **Azure** needs Container Apps, Container Registry, Managed Identity and Log Analytics. The deployer needs permission to create the group, deploy its resources, push to the registry and grant the managed identity registry pull access.
- **Cloudflare** needs Pages, a workers.dev subdomain, Workers Paid with Containers, a Zero Trust organization and the Cloudflare identity provider. Follow the [Dashboard permissions guide](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/api-tokens/#dashboard-permissions). Scope both API tokens to this account.
- **Deployment** uses `CLOUDFLARE_ACCOUNT_ID` and `CLOUDFLARE_API_TOKEN`. Grant write access for Cloudflare Pages, Workers Scripts, Containers, Workers Observability and Access Apps and Policies, plus read access for Access Organizations, Identity Providers and Groups.
- **Runtime** uses a separate `CLOUDFLARE_DASHBOARD_READ_TOKEN`. Grant Pages Metadata Read, Workers Metadata Read-Only and Workers Observability Read. The Dashboard needs no Azure management credentials.

Inject the tokens from a secret store into the deployment process. Keep them out of source, build logs and Astro's public variables. The integration derives a separate ingestion key by default. To keep that key stable across deployment token changes, supply an independent `CLOUDFLARE_DASHBOARD_OTLP_KEY` with 32–256 random URL-safe characters. Protect deployment state as well.

Run this from `samples/hybrid` after installing the npm dependencies. Replace the email with a developer's Cloudflare identity. `DashboardEmail` selects `ExplicitUsers` for CI and account-owned tokens. Omit it only for an interactive deployment with a user token that also has User Details Read for `DeployerOnly`.

```powershell
$hostPath = './Hybrid.AppHost/Hybrid.AppHost.csproj'
$env:DashboardEmail = 'developer@example.com'
$env:PagesProject = 'aphybrid-' + [guid]::NewGuid().ToString('N').Substring(0, 10)
$env:Azure__SubscriptionId = az account show --query id -o tsv
$env:Azure__TenantId = az account show --query tenantId -o tsv
$env:Azure__Credential = 'AzureCli'
$env:Azure__Location = 'eastus2'
$env:Azure__ResourceGroup = "rg-$env:PagesProject"
az group create --subscription $env:Azure__SubscriptionId --name $env:Azure__ResourceGroup --location $env:Azure__Location --tags "Sample=$env:PagesProject"
aspire deploy --apphost $hostPath --environment $env:PagesProject --clear-cache
```

Keep the generated project name and settings for retries and cleanup. The sample uses that name for the Pages project, the Dashboard application and the Aspire deployment environment. The Dashboard's own environment name is `hybrid`. Use `--clear-cache` only with an isolated environment. It clears the selected deployment cache and skips saving state.

## Verify both clouds in one Dashboard

Open the **Cloudflare Dashboard** URL in the deployment output and sign in through Cloudflare Access. In **Resources**, look for the Azure Container Apps environment and `api`, the Pages site and the `edge` Worker deployed as `<PagesProject>-edge`. Inspect references to the API. The API's health comes from an HTTPS GET to `/health`. The Dashboard has no Azure console log stream, replica inventory or Azure management commands. Use **Structured logs** for API logs.

Open `https://<PagesProject>.pages.dev` and look for **API connected**. Click **Refresh** to send a fresh browser request directly to Azure. After DNS and TLS are ready, verify two more requests and make a separate request through the Worker. Substitute your account's workers.dev subdomain.

```powershell
node smoke.mjs "https://$env:PagesProject.pages.dev" $env:Azure__Location
$workersSubdomain = '<your-workers-subdomain>'
$probe = Invoke-RestMethod "https://$($env:PagesProject)-edge.$workersSubdomain.workers.dev/api/status"
$probe.requestId
```

1. Search **Structured logs** for the request ID shown on the site. Open the API log's trace to inspect `GET /api/status`. In **Metrics**, look for `http.server.request.duration`.
2. Search for the value of `$probe.requestId`. Look for both `Hybrid edge probe reached Azure` and `Hybrid API served status request`. Cloudflare can take several minutes to export logs and traces. While waiting, select **edge → Console logs** to confirm the Worker reached the API. The request ID links the two services even when their trace IDs differ.

## How the handoff works

- `cloudflare.AddSharedDashboard("shared-dashboard")` creates the shared resource. `.WithSharedDashboard(dashboard, healthPath: "/health")` enrolls the Azure API and disables the managed Azure Dashboard for the entire Container Apps environment during deployment. Local runs use Aspire's regular Dashboard.
- The AppHost assigns each compute environment explicitly. Cloudflare supplies the OTLP/HTTP protobuf endpoint and a secure Azure parameter for the exporter header. The API uses Service Defaults and ASP.NET Core instrumentation. Static Pages files emit no server telemetry. Cloudflare Observability exports the [Worker's](Hybrid.Worker/index.mjs) logs and traces.
- Aspire builds and deploys the API with external HTTPS ingress. The API allows zero replicas, but periodic health probes can keep it running. Omit `healthPath` to avoid that traffic. A cold start may require a refresh.
- `BuildOnDeploy = true` delays the Pages build until the Azure hostname is available. Astro embeds the public `PUBLIC_API_URL` in HTML. Wrangler publishes `dist` to the project's `master` production branch. The deployment-only Worker receives the same public origin and only accepts `GET /api/status` without a query string.
- The status endpoint is public and returns diagnostic data only. CORS allows the production Pages origin during deployment and the Astro development origin locally. CORS does not authenticate clients. Preview domains are excluded. If Pages assigns a suffixed hostname, choose a new globally unique project name or update `SITE_ORIGIN` to the exact assigned origin before redeploying.
- Deployment is not atomic. If a Cloudflare step fails after Azure succeeds, fix the error and repeat the deploy command with the same names and settings.

## Cleanup

The registry, logs, containers, requests and telemetry can incur charges. Check the account, project, group and subscription, especially after a partial deployment. Keep the deployment credentials available until removal succeeds. Run the Cloudflare destroy step with the original AppHost and environment, then delete only the dedicated Azure test group after reviewing its contents.

```powershell
wrangler pages project list
az resource list --subscription $env:Azure__SubscriptionId --resource-group $env:Azure__ResourceGroup --output table
aspire do cloudflare-destroy-cloudflare --apphost $hostPath --environment $env:PagesProject
```

Verify the sample's Pages project, Workers, Dashboard container, Access application and Observability destinations are gone. Check the Cloudflare registry for sample images. Resolve any cleanup errors before revoking credentials.

```powershell
az group delete --subscription $env:Azure__SubscriptionId --name $env:Azure__ResourceGroup
az group exists --subscription $env:Azure__SubscriptionId --name $env:Azure__ResourceGroup
```

Confirm the group check returns `false`. Revoke both temporary Cloudflare tokens and remove test secrets from your shell and secret store.

See [Aspire's Azure deployment settings](https://aspire.dev/deployment/azure/) and [Cloudflare's Astro guide](https://developers.cloudflare.com/pages/framework-guides/deploy-an-astro-site/) for provider details.
