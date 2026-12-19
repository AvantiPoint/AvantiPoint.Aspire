# Cloudflare playground

The C# AppHost registers the API and seeder by path with Aspire 17's `AddDotnetProject`. Run the commands below from the repository root with the Aspire 17.0.2 CLI, .NET 10 SDK, Node.js 24, Wrangler and Docker installed.

```sh
npm ci --prefix samples/playground/CloudflarePlayground.Web
aspire run
```

Local runs use MinIO for R2 and SQLite for D1. The seeder uploads `data.json` before the API starts. Open the `web` endpoint in the dashboard to view the data, or check `/data` on the API's HTTP endpoint. The AppHost supplies this endpoint to Vite as `VITE_API_URL`. Local runs need no Cloudflare credentials.

## Inspecting telemetry

Open the web app to fetch the R2 data, then choose **Record a visit in D1** to send a `POST /visits` request. In the Aspire dashboard, select `api` and look for the visit log entry, the request trace and the `http.server.request.duration` metric. Metrics can take a minute to appear.

The API and local seeder share [OpenTelemetry defaults](ServiceDefaults.cs). Both use the OTLP settings supplied by Aspire or the deployed container. The AppHost configures the deployed dashboard for application `cloudflare-playground` and environment `demo`. Choose distinct names for separate deployments. Replace the dashboard configuration callback with `.WithDashboard(false)` to skip deploying the dashboard and keep the local Aspire dashboard.

## Publishing to Cloudflare

Use an isolated test account for this sample. The API exposes unauthenticated writes to R2 and D1. Protect those routes before allowing public traffic.

The Pages build needs the public API hostname. Set the two deployment parameters on the AppHost, replacing the example hostname and zone ID with your own.

```sh
dotnet user-secrets set "Parameters:api-hostname" "api.example.com" --project samples/playground/CloudflarePlayground.AppHost
dotnet user-secrets set "Parameters:zone-id" "<cloudflare-zone-id>" --project samples/playground/CloudflarePlayground.AppHost
```

Aspire uses the hostname to build `VITE_API_URL` as `https://api.example.com` and attaches the custom domain to the container Worker during deployment. Supply `CLOUDFLARE_API_TOKEN` and `CLOUDFLARE_ACCOUNT_ID` to the AppHost for provisioning.

For the hosted Dashboard, also set `CLOUDFLARE_DASHBOARD_READ_TOKEN` to a separate read-only token. Review [Dashboard permissions](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/api-tokens/#dashboard-permissions), including Cloudflare Access and native Worker exports. The default policy admits the deploying user. For CI, set [an explicit audience](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/deployment/#ci-deployments).

Set both runtime secrets on the API's Worker before sending traffic. Use Cloudflare's secret UI or `wrangler secret put`. Replace each placeholder with the actual production resource name or credential.

| Worker secret | Connection string |
| --- | --- |
| `ConnectionStrings__uploads` | `Endpoint=https://<account-id>.r2.cloudflarestorage.com;AccessKey=<r2-key>;SecretKey=<r2-secret>;Bucket=<bucket-name>;Region=auto` |
| `ConnectionStrings__catalog` | `Provider=D1;AccountId=<account-id>;Database=<database-name>;Token=<d1-token>` |

The local seeder is excluded from deployment. Upload the sample [seeder payload](CloudflarePlayground.Seeder/Program.cs) to the R2 bucket as `data.json` for the deployed frontend.
