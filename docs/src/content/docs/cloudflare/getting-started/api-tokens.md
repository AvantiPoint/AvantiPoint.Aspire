---
title: "API Tokens & Scopes"
description: "Choose Cloudflare API token permissions for the services you deploy, and keep provisioning tokens separate from R2 runtime credentials."
---


The integration (and `wrangler`) authenticate to Cloudflare with an **API token**. This is the single most important piece to get right: the token must carry the permissions for the services you deploy — no more, no less.

:::note
This API token is **not** the same as the R2 S3 credentials your app uses at runtime. Those are separate — see [R2 S3 Credentials](../r2-credentials/).
:::


## Create a token

1. For an interactive deployment with the default Dashboard policy, create a user API token at **[My Profile → API Tokens](https://dash.cloudflare.com/profile/api-tokens)**. For CI, use an [account-owned token](https://developers.cloudflare.com/fundamentals/api/get-started/account-owned-tokens/) where supported by your services. Configure an explicit [Dashboard audience](../../dashboard/deployment/#ci-deployments).
2. Select **Create Token → Create Custom Token**.
3. Add the **permissions** for the services you'll deploy (see the table below).
4. Set **Account Resources** to your account, and **Zone Resources** to the specific zone(s) only if you use custom domains.
5. Create the token and **copy it now** — Cloudflare shows the secret only once.

Provide it to the integration via the `CLOUDFLARE_API_TOKEN` environment variable (or an Aspire parameter — see [Quickstart](../quickstart/)).

## Which permissions do I need?

The AppHost aggregates the permissions its resources need. Preflight verification checks whether the token is active; it does not inspect its permission policy. Cloudflare service APIs enforce permissions during provisioning and deployment. Grant the union of the rows that apply:

| If you deploy… | Permission group | Level | Category |
| --- | --- | --- | --- |
| **Interactive Dashboard with `DeployerOnly`** | User Details | Read | User |
| **R2 buckets** (`…Hosting.Cloudflare.R2`) | Workers R2 Storage | Edit | Account |
| **Containers / .NET APIs** (`…Hosting.Cloudflare`) | Workers Scripts and Containers | Edit | Account |
| **D1 databases** | D1 | Edit | Account |
| **Workers AI** | Workers AI | Read | Account |
| **AI Gateway** | AI Gateway | Edit | Account |
| **Vectorize indexes** | Vectorize | Edit | Account |
| **Workers KV namespaces** | Workers KV Storage | Edit | Account |
| **Queues** | Queues | Edit | Account |
| **Hyperdrive configurations** | Hyperdrive | Edit | Account |
| **Pages** (`…Hosting.Cloudflare.Pages`) | Cloudflare Pages | Edit | Account |
| **Custom domains** (`WithCustomDomain`) | DNS | Edit | Zone |
| **Custom domains** (`WithCustomDomain`) | Zone | Read | Zone |

Hand-authored Workers also need **Workers Scripts: Edit** to deploy. Wrangler's Worker deletion command may additionally list legacy Workers Sites KV namespaces and require **Workers KV Storage: Read**, even for a Worker without KV bindings. This is a teardown requirement, not an R2 or Worker deployment requirement. If that auxiliary check fails after the Worker has been deleted, verify the Worker is absent before retrying or changing token permissions.

:::note
Cloudflare groups permissions into **Account**, **Zone**, and **User** categories, each granted at **Edit** or **Read**. Permission-group *names* are cosmetic and can change in the dashboard; if a name differs, search for the closest match in the right category. The authoritative, current list is the [API token permissions reference](https://developers.cloudflare.com/fundamentals/api/reference/permissions/).
:::


## Dashboard permissions

The [hosted Dashboard](../../dashboard/deployment/) is enabled by default. Add the permissions below to `CLOUDFLARE_API_TOKEN` for the features in use. Scope them to the deployment account and any relevant zones. Cloudflare also calls Edit permissions *Write*.

| Feature | Deployment token permissions |
| --- | --- |
| Dashboard Worker, Durable Object, container and ingestion Worker | Workers Scripts Write and Containers Write |
| Cloudflare Access application and policies | Access: Apps and Policies Write and Access: Organizations, Identity Providers, and Groups Read |
| Creating a missing Cloudflare identity provider | Access: Organizations, Identity Providers, and Groups Write. Have the administrator configure it beforehand to avoid granting this permission. |
| Default `DeployerOnly` policy | User Details Read on the deploying user's token, for identity discovery |
| Custom Dashboard or ingestion hostname | Zone Read and Workers Routes Write on the relevant zones |
| Native Worker log and trace exports | Workers Observability Write and Workers Scripts Write |
| Container OTLP configuration or signed restarts | Workers Scripts Write for Worker secrets. Restart uses a separate signing key at runtime. |

### Live resource token

Set `CLOUDFLARE_DASHBOARD_READ_TOKEN` to a **separate, read-only** token for the deployed Resource Service. It is required with the default `LiveResources = true`. Grant only the rows for resources in the AppHost. Disable live access for a static inventory without this token. The Dashboard does not need a Cloudflare write token to run.

| Data | Read permission |
| --- | --- |
| Worker deployments, domains and logs | Workers Metadata Read-Only. For observability queries, use Workers Observability Read where required. |
| Container applications and instance counts | Containers Read |
| Pages deployments | Pages Metadata Read |
| R2 buckets | Workers R2 Storage Read |
| D1 databases | D1 Metadata Read |
| KV namespaces | Workers KV Storage Metadata Read |
| Queues | Queues Metadata Read |
| Vectorize indexes | Vectorize Read |
| Hyperdrive configurations | Hyperdrive Read |
| AI Gateway | AI Gateway Metadata Read |

Some read scopes can grant more access than the metadata the Resource Service requests. Limit the account and resources wherever Cloudflare supports it. Review [what users can see and do](../../dashboard/resources/) before granting access.

## Application permissions by scenario

These are the application permissions alone. Include the Dashboard permissions above unless you [disable Dashboard deployment](../../dashboard/deployment/#disable-deployment).

- **R2 only** requires *Workers R2 Storage: Edit*.
- **API container and R2** also require *Workers Scripts: Edit* and *Containers: Edit*.
- **Full stack (API + Pages + R2):** add *Cloudflare Pages: Edit*.
- **+ custom domains:** add *DNS: Edit* and *Zone: Read*, scoped to the relevant zone(s).

## How validation works

The integration checks [token status](https://developers.cloudflare.com/fundamentals/api/how-to/test-token/) before provisioning. Both account-owned and user tokens use `CLOUDFLARE_API_TOKEN` with `CLOUDFLARE_ACCOUNT_ID`. Token verification itself does not require User Details Read. The interactive Dashboard policy needs that permission to identify the person deploying.

A successful preflight does **not** establish that the token has these scopes or access to the intended account and zones. An active but under-scoped token can fail later, after earlier resources have been provisioned.

## Security tips

- Use a dedicated, narrowly scoped token for CI, and review access when its owner changes.
- Scope **Zone Resources** to specific zones rather than *All zones* when you can.
- Store the token as a **secret** (GitHub Actions secret, user-secrets) — never commit it.
- Rotate tokens periodically; you can roll or delete them from the same dashboard page.
