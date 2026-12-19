# AvantiPoint Aspire for Cloudflare

[![CI](https://github.com/AvantiPoint/AvantiPoint.Aspire/actions/workflows/ci.yml/badge.svg)](https://github.com/AvantiPoint/AvantiPoint.Aspire/actions/workflows/ci.yml)
[![Docs](https://github.com/AvantiPoint/AvantiPoint.Aspire/actions/workflows/docs.yml/badge.svg)](https://github.com/AvantiPoint/AvantiPoint.Aspire/actions/workflows/docs.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

📖 **[Documentation & getting-started guides](https://avantipoint.github.io/AvantiPoint.Aspire/)** — finding your Account/Zone IDs, scoping API tokens, R2 credentials, wrangler auth, and more.

Hosting and .NET client integrations for modeling, provisioning and deploying Cloudflare resources with [Aspire](https://aspire.dev). Use local emulators during development and `aspire deploy` for Cloudflare deployment.

See the [service overview](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/introduction/) for supported resources and emulator behavior. The project is under active development. Preflight verifies token activeness; service APIs enforce permissions during provisioning and deployment.

[Deploy to Azure and Cloudflare together](samples/hybrid/README.md) with one `aspire deploy` command. Inspect a .NET 11 API on Azure Container Apps, an Astro site on Cloudflare Pages and a Cloudflare Worker in one Aspire Dashboard. Use a request ID to follow a Worker call into the API.

## Packages

| Package | Description |
| --- | --- |
| `AvantiPoint.Aspire.Hosting.Cloudflare` | Cloudflare environment, Aspire Dashboard, publish/deploy pipeline, token verification, Containers and custom domains. |
| [`AvantiPoint.Aspire.Hosting.Cloudflare.Azure`](src/AvantiPoint.Aspire.Hosting.Cloudflare.Azure/README.md) | Share the Cloudflare Dashboard with Azure Container Apps. Includes OTLP settings, resource relationships and optional HTTPS health checks. |
| `AvantiPoint.Aspire.Hosting.Cloudflare.R2` | R2 bucket hosting: provisioning via the Cloudflare API plus a local MinIO S3 emulator (`.RunAsEmulator()`) for `aspire run`. |
| `AvantiPoint.Aspire.Hosting.Cloudflare.D1` | D1 database hosting: provisioning via the Cloudflare API plus a local SQLite emulator (`.RunAsEmulator()`) for `aspire run`. |
| `AvantiPoint.Aspire.Hosting.Cloudflare.Pages` | Cloudflare Pages hosting: `.PublishAsCloudflarePages(...)` attaches to an Aspire JavaScript app (`AddViteApp`/`AddNodeApp`) and deploys its build output. |
| `AvantiPoint.Aspire.Cloudflare.R2` | R2 **client** integration: registers a R2-tuned `IAmazonS3` (and `IR2Client`) from the configured connection string. |
| `AvantiPoint.Aspire.Cloudflare.D1` | D1 **client** integration: registers an `ID1Client` (SQLite locally, the D1 HTTP API deployed) from the configured connection string. |
| `AvantiPoint.Aspire.Hosting.Cloudflare.AI` | Cloudflare AI hosting: models a Workers AI / AI Gateway resource and runs a local Ollama server (`.RunAsEmulator()`) for `aspire run`. |
| `AvantiPoint.Aspire.Cloudflare.AI` | AI **client** integration: registers `Microsoft.Extensions.AI` `IChatClient`/`IEmbeddingGenerator` (Ollama locally, Cloudflare deployed) from the configured connection string. |
| `AvantiPoint.Aspire.Hosting.Cloudflare.Vectorize` | Vectorize hosting: provisioning via the Cloudflare API plus an in-memory vector store (`.RunAsEmulator()`) for `aspire run`. |
| `AvantiPoint.Aspire.Cloudflare.Vectorize` | Vectorize **client** integration: registers an `IVectorizeClient` (in-memory locally, the Vectorize v2 HTTP API deployed) from the configured connection string. |
| `AvantiPoint.Aspire.Hosting.Cloudflare.KV` | Workers KV hosting: provisioning via the Cloudflare API plus an in-memory store (`.RunAsEmulator()`) for `aspire run`. |
| `AvantiPoint.Aspire.Cloudflare.KV` | Workers KV **client** integration: registers an `ICloudflareKVClient` (in-memory locally, the KV HTTP API deployed). |
| `AvantiPoint.Aspire.Hosting.Cloudflare.Queues` | Queues hosting: provisioning via the Cloudflare API plus an in-memory queue (`.RunAsEmulator()`) for `aspire run`. |
| `AvantiPoint.Aspire.Cloudflare.Queues` | Queues **client** integration: registers an `IQueueClient` (in-memory locally, the Queues HTTP API deployed). |
| `AvantiPoint.Aspire.Hosting.Cloudflare.Hyperdrive` | Hyperdrive hosting (hosting-only): `PublishAsHyperdrive(...)` provisions a Hyperdrive config at deploy from a production database connection string. |
| `AvantiPoint.Aspire.Hosting.Extensions` | General Aspire host helpers, e.g. `AddDeploymentParameter` — parameters required at deploy but optional in local development. |

## Getting started

Use Aspire 17.0.2 with a .NET 10 SDK. Follow the [quickstart](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/quickstart/) for a complete R2/API/Pages example. Install hosting packages in the AppHost and client packages in the consuming .NET services.

**Upgrading from Aspire 13.6?** Follow the [Aspire 17 migration guide](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/upgrade-to-aspire-17/) before deploying. Cloudflare Containers now read connection strings and other runtime settings from Worker bindings. Configure those bindings before serving traffic.

## Aspire Dashboard on Cloudflare

`AddCloudflareEnvironment()` includes a hosted Aspire Dashboard by default. Local runs use the standard Aspire Dashboard. Deployment adds a Cloudflare Container and Workers, protects the UI with Cloudflare Access and uses a dedicated read-only token for live status. Review the [prerequisites and examples](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/deployment/), [permissions](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/getting-started/api-tokens/#dashboard-permissions) and [operating costs](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/operations/) before deploying.

The default interactive policy admits the deploying user. For CI, configure an explicit audience. To skip the hosted Dashboard in C#, use `builder.AddCloudflareEnvironment().WithDashboard(false)`. In TypeScript, use `await environment.withDashboard({ enabled: false })` on the Cloudflare environment. This leaves previously deployed resources in place.

For a [shared Dashboard](https://avantipoint.github.io/AvantiPoint.Aspire/cloudflare/dashboard/deployment/#share-with-azure-container-apps), create `var dashboard = cloudflare.AddSharedDashboard("shared-dashboard");` and call `.WithComputeEnvironment(azure).WithSharedDashboard(dashboard)` on each Azure app to include. This disables the managed Dashboard for that Azure environment during deployment. Cloudflare Access governs the combined view.

## Development

See [CONTRIBUTING.md](CONTRIBUTING.md) for build and test commands, integration-test requirements and contribution guidance. See [SECURITY.md](SECURITY.md) before sharing deployment artifacts or reporting a vulnerability.

## TypeScript AppHosts

Aspire 17 generates a TypeScript SDK from the same hosting integrations used by C# AppHosts. See the [TypeScript sample](samples/typescript/README.md) for local project references, callback configuration and credential-free interop validation.

## License

[MIT](LICENSE)
