# One Aspire deployment to Azure and Cloudflare

[Hybrid.AppHost](Hybrid.AppHost/AppHost.cs) sends a .NET 11 ASP.NET Core API to Azure Container Apps and a static Astro site to Cloudflare Pages. Click **Refresh** in the site to make another browser request to the API and see its runtime, configured region, timestamp and request ID.

## Run locally

Use the .NET 11 SDK, the .NET 10 runtime for the AppHost, Aspire CLI 17.0.2 and Node.js 24 with npm. Run these commands from `samples/hybrid` in PowerShell.

```powershell
npm ci --prefix Hybrid.Web
$hostPath = './Hybrid.AppHost/Hybrid.AppHost.csproj'
aspire run --apphost $hostPath
```

Open [the local site](http://localhost:4321). The API listens on [localhost:5278](http://localhost:5278/api/status). Use `node smoke.mjs` from a second terminal to check the connection. Local development needs no cloud credentials. The lockfile pins `css-what` under SVGO to address the parser advisories in version 7. Recheck this override when SVGO updates its own dependency. The sample has its own `Hybrid.slnx` so the library solution can still build with .NET 10.

## Deploy both applications

Install Docker with Linux containers, Azure CLI with Bicep and Wrangler 4 on PATH. Sign in to Azure and choose the subscription you intend to use with `az account set --subscription <id>`. Check `az account show` before continuing, especially if different tenants use different identities.

Use an Azure subscription with Container Apps, Container Registry, Managed Identity and Log Analytics available. The deployer needs permission to create the group, deploy its resources, push to the registry and grant the managed identity registry pull access. Use a Cloudflare account with Pages Edit permission and set `CLOUDFLARE_ACCOUNT_ID` and `CLOUDFLARE_API_TOKEN` in your shell or CI secret store. For interactive Pages-only deployments you can also sign in with Wrangler 4.103.0 or later.

```powershell
wrangler login
wrangler whoami
$env:CLOUDFLARE_ACCOUNT_ID = '<your account ID>'
$env:CLOUDFLARE_API_TOKEN = (wrangler auth token --json | ConvertFrom-Json).token
```

Keep these values private. Use a scoped API token in CI. The Pages-only preflight can verify a Wrangler OAuth session by reading projects in the selected account. Cloudflare checks write access during deployment.

Run the following once from `samples/hybrid` after installing the npm dependencies. The random name keeps the Pages project, Azure resource group and Aspire deployment state separate from existing deployments. Keep these values for retries and cleanup.

```powershell
$hostPath = './Hybrid.AppHost/Hybrid.AppHost.csproj'
$env:PagesProject = 'aphybrid-' + [guid]::NewGuid().ToString('N').Substring(0, 10)
$env:Azure__SubscriptionId = az account show --query id -o tsv
$env:Azure__TenantId = az account show --query tenantId -o tsv
$env:Azure__Credential = 'AzureCli'
$env:Azure__Location = 'eastus2'
$env:Azure__ResourceGroup = "rg-$env:PagesProject"
az group create --name $env:Azure__ResourceGroup --location $env:Azure__Location --tags "Sample=$env:PagesProject"
aspire deploy --apphost $hostPath --environment $env:PagesProject
```

Open `https://<PagesProject>.pages.dev` and look for **API connected**. Once DNS and TLS are ready, run the smoke test to verify the deployed page and two fresh API calls.

```powershell
node smoke.mjs "https://$env:PagesProject.pages.dev" $env:Azure__Location
```

## How the handoff works

- Aspire builds the API container, provisions Azure infrastructure and deploys the API with external HTTPS ingress. The API can scale down to zero. A cold start may require a refresh.
- The AppHost explicitly assigns each compute environment. It excludes the JavaScript resource from container publishing and makes the Cloudflare deployment wait for Aspire's compute deployment steps.
- `BuildOnDeploy = true` delays the Pages build until Azure's hostname is available. The AppHost uses the Container Apps endpoint expression for `PUBLIC_API_URL`. Astro embeds this public origin in static HTML. Wrangler uploads `dist` to the project's `master` production branch. The Cloudflare Dashboard is disabled because Pages only serves static assets.
- The status endpoint is public and returns diagnostic data only. CORS allows the production Pages origin during deployment and the Astro development origin locally. CORS does not authenticate clients. Preview domains are excluded. If Pages assigns a suffixed hostname, choose a new globally unique project name or update `SITE_ORIGIN` to the exact assigned origin before redeploying.
- Reuse the same project, group and Aspire environment and rerun just `aspire deploy` to update both. Deployment is not atomic. If the Pages build or upload fails after Azure succeeds, fix the error and rerun with the same settings.

## Cleanup

Azure can charge for the registry, logs and running containers. Only remove the dedicated test resources after verifying the project and group. If provisioning stopped halfway, remove only the resources that were created.

```powershell
wrangler pages project list
az resource list --resource-group $env:Azure__ResourceGroup --output table
wrangler pages project delete $env:PagesProject
az group delete --subscription $env:Azure__SubscriptionId --name $env:Azure__ResourceGroup
Remove-Item Env:CLOUDFLARE_API_TOKEN
```

See [Aspire's Azure deployment settings](https://aspire.dev/deployment/azure/) and [Cloudflare's Astro guide](https://developers.cloudflare.com/pages/framework-guides/deploy-an-astro-site/) for provider details.
