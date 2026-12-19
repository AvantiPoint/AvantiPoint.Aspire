---
title: "Resources and commands"
description: "Understand the Cloudflare Resource Service, distinguish deployment state from process health and control access to console logs and container restarts."
---

Open **Resources** in the [deployed Dashboard](../deployment/) to see the application and environment you selected. Start with the resource name and its relationships, then inspect the available Cloudflare status and endpoints. For application exceptions and request timing, use [structured logs and traces](../telemetry/).

## How the Resource Service works

The Dashboard runs alongside a .NET Resource Service in one Cloudflare Container. The AppHost can stop after deployment. It does not need to maintain a connection from your machine to Cloudflare.

1. At publish time, the integration builds an inventory of the resources it will deploy. Resource names, types, relationships and selected provider metadata identify the objects to query.
2. The official Aspire Dashboard subscribes to a private gRPC service inside the container. The service sends an initial snapshot, then changes as it polls Cloudflare. A reconnect requests a fresh snapshot.
3. With `LiveResources` enabled, the service uses a [dedicated read-only token](../../getting-started/api-tokens/#live-resource-token) to query the selected account. `PollSeconds` accepts 10–3,600 seconds and defaults to 60. Faster polling increases API traffic.
4. With `LiveResources` disabled, the published inventory remains available. It cannot confirm current deployment health or fetch new Cloudflare logs.

The Worker protects browser sessions with Cloudflare Access. The private Resource Service uses a separate key and has no public gRPC route. Browser users do not receive the read token. Neither the AppHost's terminal nor interactive prompts, uploads or an arbitrary command shell are exposed.

## Read the resource list

| Resource | What to look for |
| --- | --- |
| Workers | Deployment information and available endpoints. An idle Worker has no continuous process to check. |
| Cloudflare Containers | Application state and instance counts. Zero active instances can mean the service is sleeping. Send a request before diagnosing a cold start. |
| Pages | Deployment status. Confirm the frontend also calls the intended API URL. |
| Azure Container Apps | Enrolled apps under their Azure environment, public ingress URLs when available and optional HTTP health observations. |
| R2, D1, KV, Queues, Vectorize and Hyperdrive | Provider metadata for the configured resource. Provisioning alone does not verify that the application can read or write data. |
| Workers AI and AI Gateway | Workers AI is a logical resource. A configured gateway has separate provider metadata. |

A missing status can mean that Cloudflare has no equivalent health signal or the token cannot read it. Verify the account, resource name and permissions before concluding a service is down. Make a real application request to test readiness.

## Azure health checks

The [shared Dashboard](../deployment/#share-with-azure-container-apps) reads Azure resource names and relationships from the AppHost and resolves ingress URLs from deployment outputs. It has no Azure management credential. The Azure environment groups the enrolled apps. The Dashboard does not discover other apps in that environment or report replica counts, Azure console streams or Azure restart commands.

With live monitoring enabled, `healthPath: "/health"` requests an unauthenticated HTTPS GET on each poll. Choose a safe, read-only route on a public `*.azurecontainerapps.io` endpoint. The probe accepts no query string, follows no redirects and sends no Cloudflare credentials. A 2xx response indicates healthy, a 5xx indicates unhealthy and other responses or timeouts leave health unknown. The HTTP result describes the route, not the process lifecycle.

Polling can generate traces, increase costs and keep a scale-to-zero Container App awake. Omit `healthPath` to keep the resource and [application telemetry](../telemetry/#azure-container-apps) without generating probe requests.

## Console logs

Console output for supported Workers and Containers comes from Cloudflare Workers Logs. Enable the relevant observability settings and give the read token permission to query logs. Allow for ingestion and polling delays. The console is separate from the OTLP structured log stream. A successful OTLP export alone does not guarantee console output.

Treat log access as access to application data. Avoid logging credentials, full request bodies and personal information. Filtering cannot remove every sensitive value an application may emit.

## Optional container restart

Commands are off by default. To enable restart for supported managed application containers, set `AllowRestart` to `true` in the [Dashboard configuration](../deployment/#ci-deployments) and supply `CLOUDFLARE_DASHBOARD_COMMAND_TOKEN` to the deployment as a separate cryptographically random signing key of at least 32 characters. Keep live resources enabled. Redeploy the Dashboard and affected application Workers together.

:::caution
**Every user who can open this Dashboard can invoke an enabled restart.** Choose the Access audience accordingly. A restart can interrupt requests and discard in-memory state.
:::

The Resource Service accepts only the supported command for a resource in the current inventory. It signs the request for that application's Worker. The signing key is separate from the Cloudflare API token and the OTLP credential. A failed or unavailable restart does not grant broader control over Cloudflare resources. Check the target Worker and verify a new application request before retrying.
