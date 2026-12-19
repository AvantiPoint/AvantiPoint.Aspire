---
title: "Cloudflare Prerequisites"
description: "Prepare your Cloudflare account, Aspire tooling, .NET SDK, Node.js, and Wrangler before running or deploying AvantiPoint Aspire integrations."
---


## A Cloudflare account

You'll need a [Cloudflare account](https://dash.cloudflare.com/sign-up). For **custom domains**, you also need a domain (zone) added to that account.

## Tooling

| Tool | Needed for | Install |
| --- | --- | --- |
| **An SDK supporting .NET 10 targets** | Building the hosting integrations and .NET services | <https://dotnet.microsoft.com/download> |
| **Aspire CLI 17.0.2** | C# and TypeScript AppHosts, `aspire run` and `aspire deploy` | `dotnet tool install -g Aspire.Cli --version 17.0.2` |
| **Docker** | The local MinIO R2 emulator during `aspire run`, and building container images | <https://docs.docker.com/get-docker/> |
| **wrangler** | Deploying Pages and Containers (`aspire deploy`) | `npm install -g wrangler` |
| **Node.js** | TypeScript AppHosts and JavaScript apps for Pages; Node 24 is tested by the sample | <https://nodejs.org> |

:::note
There's no SDK *workload* to install. The C# examples use `Microsoft.NET.Sdk` with the `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet` packages. TypeScript AppHosts use the CLI-generated SDK connected to the same .NET hosting integrations. The **Aspire CLI** drives `aspire run`/`aspire deploy` for either language.
:::

:::tip
For a **local R2-only dev loop** you don't need wrangler, a Cloudflare token, or even an account — just Docker. The emulator handles everything until you `aspire deploy`.
:::


## Dashboard deployment

The [Aspire Dashboard](../../dashboard/deployment/) deploys by default. Use a Cloudflare account with Containers available on the Workers Paid plan, an existing Zero Trust organization, Docker capable of building Linux AMD64 images and a recent Wrangler 4 release with Container image management and `deploy --secrets-file`. Prepare the [deployment and read-only tokens](../api-tokens/#dashboard-permissions) separately.

## Install the packages

For existing projects, follow [Upgrade to Aspire 17](../upgrade-to-aspire-17/). For new projects, follow the [quickstart](../quickstart/) package setup for your AppHost language. C# uses project package references. TypeScript lists packages in `aspire.config.json` and runs `aspire restore`. Client packages belong in the consuming .NET service in either case.
