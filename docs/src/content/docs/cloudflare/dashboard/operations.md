---
title: "Dashboard operations and troubleshooting"
description: "Choose a Dashboard image, manage retention and cost, recover interrupted Cloudflare deployments and diagnose sign-in, resource and OTLP issues."
---

## Deployment lifecycle

| Command | Effect |
| --- | --- |
| `aspire run` | Starts the local Aspire experience. It does not provision a hosted Dashboard. |
| `aspire publish` | Generates the Dashboard image recipe, Resource Service, resource inventory and Worker configuration. A standalone publish has no Access audience for browser sessions. |
| `aspire deploy` | Reconciles the hosted resources and Access policy, supplies Worker secrets and reports the browser and ingestion endpoints. |
| `aspire destroy` | Tears down the environment's managed resources, subject to ownership checks and each resource's deletion policy. Review [cleanup](#cleanup) first. |

The account, application and environment identify the deployment. The application defaults to the AppHost application name and the environment defaults to the Cloudflare resource name followed by a hyphen and the host environment name. Use 1–128 characters, starting with a letter or digit. The remaining characters can include letters, digits, dots, underscores and hyphens. Specify `ApplicationName` and `EnvironmentName` explicitly for CI, especially when build directories or project names vary. Use distinct identities for staging and production.

Keep generated files private. `resources.json` contains deployment metadata, including resource names and relationships. The published Worker configuration is not a substitute for the Access application or runtime secrets.

## Choose a Dashboard version

Leave `Version` unset to follow the AppHost SDK automatically. The integration reads the resolved `Aspire.Hosting.AppHost` version for .NET and the SDK's `Aspire.Hosting` version for TypeScript. It requests that exact image first. If Microsoft publishes an AppHost patch without a matching Dashboard image, deployment warns and selects the newest stable patch with the same major and minor version.

When upgrading, remove the separate Dashboard version call from C# and TypeScript AppHosts and regenerate the TypeScript SDK with `aspire restore`. For a deliberate rollback or a latest-stable deployment, set `Version` in the [Dashboard options](../deployment/#ci-deployments).

| Selection | Behavior |
| --- | --- |
| Omitted | Follow the AppHost version with the same-line fallback described above. |
| Exact stable version, such as `17.0.1` | Require that exact published release. An unavailable patch fails resolution. |
| `latest-stable` | Resolve the newest stable release. A newer unsupported line fails validation. |

The supported Dashboard lines are 17.0.x and 13.6.x. The hosting packages still target Aspire 17. Release selection checks Microsoft's `mcr.microsoft.com/aspire/dashboard` and historical `mcr.microsoft.com/dotnet/aspire-dashboard` repositories and pins a verified Linux AMD64 image digest. Custom repositories and nightly tags are unsupported.

For upgrades, publish to a clean output directory, check the selected version and deploy to a test environment. Sign in, verify the inventory and make a request through an instrumented service. Confirm fresh telemetry before rolling out. Pin the last working release and redeploy if a rollback is necessary. A rollout can disconnect browser sessions.

## Runtime and cost

One Durable Object coordinates a single Dashboard Container per deployment. The default `InstanceType` is `standard-1`. Supported values are `lite`, `basic`, `standard-1`, `standard-2`, `standard-3` and `standard-4`. Dashboard data is bounded and in memory. Sleep, a replacement instance or an upgrade can clear history. The published inventory is loaded on startup and live status is refreshed from Cloudflare. For longer retention, see [telemetry forwarding](../telemetry/#forwarding-and-retention).

`IdleSeconds` accepts 0–21,600 seconds and defaults to 900. A request after sleep starts the container and can take longer than a warm request. Setting it to zero requests continuous availability through periodic warming. It does not guarantee uninterrupted service. Frequent telemetry can keep the instance active even with no browsers open.

Review [Cloudflare Containers pricing](https://developers.cloudflare.com/containers/platform/pricing/) before deploying. Budget for active container CPU, memory and disk, Worker and Durable Object usage, image storage, logs, trace exports and any external collector. The number of environments, instance size, log volume, sampling and idle policy all affect cost.

## Cleanup

To remove only the Dashboard, leave it enabled with the original settings and run the following step. Replace the last `cloudflare` with the name passed to `AddCloudflareEnvironment`.

```sh
aspire do cloudflare-destroy-dashboard-cloudflare
```

This removes the managed export destinations, ingestion and Dashboard Workers, container infrastructure and Access application. The application resources remain. Apply `WithDashboard(false)` and redeploy the application to remove its automatic telemetry settings, or deploy with new Dashboard hostnames. Until that redeployment, applications may still try to send telemetry to the removed endpoint.

:::danger
`aspire destroy` operates on the deployment, including application resources. Review deletion policies and back up data before using it. Disabling the Dashboard only skips management and does not remove a previously deployed Dashboard.
:::

Use the original account, application name, environment, hostnames and enabled Dashboard configuration. Keep the deployment credentials available. Before changing identities or moving hostnames, plan cleanup of the old deployment and confirm the desired outcome for each application resource.

If deployment or removal stops partway through, retry the same operation with the same identity. Ownership checks protect existing Workers, container applications, Access applications and images. Do not rename generated Workers, remove ownership markers or reuse their image repositories. Verify the remaining resources in Cloudflare after cleanup. Shared identity providers and unrecognized images can remain intentionally.

## Validate an isolated deployment

Use the Cloudflare account configured for integration tests. The **Integration** workflow uses the `integration` GitHub environment. Each run chooses a unique application name, checks for collisions before provisioning and verifies removal of its resources. Containers are billable. Never target a production application. If the account also hosts production services, review the scope of the credentials. Unique names protect against accidental collisions, but account-level write permissions can affect other services. Use short-lived tokens and restrict which GitHub branches can use them.

Use **Check Dashboard API access** for a read-only diagnostic. This option takes precedence over deployment. It reports which APIs the deployment token can read and whether the additional settings exist. It cannot verify write permissions. For a live run, the account needs Containers, a Workers subdomain, Zero Trust and an existing Cloudflare login provider. The test checks for the shared provider before provisioning. Grant only read access to the organization and identity providers.

- Reuse `CLOUDFLARE_ACCOUNT_ID` and `CLOUDFLARE_API_TOKEN`. If the Worker and R2 token lacks [Dashboard deployment permissions](../../getting-started/api-tokens/#dashboard-permissions), set `DASHBOARD_TEST_DEPLOY_TOKEN` on the same account to keep the scheduled tests narrowly scoped.
- Set `DASHBOARD_TEST_READ_TOKEN` to a separate read-only credential for runtime discovery and logs. Never reuse the deployment token here.
- Set `DASHBOARD_TEST_EMAIL` to the allowed test identity that can sign in through the Cloudflare provider.

Select the isolated Dashboard test when starting **Integration** manually. The test checks for collisions, deploys twice at the original version and once at an upgraded version, checks anonymous and invalid requests, and exercises both a Worker and an instrumented .NET container. It checks the API's startup ID before and after a signed restart, rejects unsigned requests and replays, and checks for forwarded .NET logs, traces and metrics and native Worker logs and traces. A separate collector Worker stores only receipt flags in a Durable Object. The fixture tests direct OTLP requests separately and checks cleanup for both containers, their images, Workers, Access and exports. The scheduled Worker and R2 tests skip this deployment.

After the run, verify the cleanup result before revoking temporary tokens. Delete the corresponding temporary secrets from the GitHub environment. Keep the original integration credentials in place.

Select the inspection option to leave the upgraded deployment running for 15 minutes while the test generates traffic. Open the link printed in the running job. Sign in with the authorized Cloudflare account. Confirm that the Worker appears in Resources, console output includes `Dashboard isolated probe`, the API resource has a structured log containing `Dashboard API isolated probe` and a counter called `dashboard.probe.requests`, synthetic structured logs include `Cloudflare Dashboard integration`, traces include `dashboard-probe` and metrics include `dashboard.probe`. Reload and verify that the Blazor WebSocket reconnects.

For a signed-in denial check, select **Dashboard** and **Inspect withdrawal** (`inspect_withdrawal`). This replaces the usual inspection window. After the second deployment, open the first notice within six minutes and confirm the test identity can see Resources. The upgrade keeps the same application and replaces its sole allowed email with a unique address under the reserved `example.invalid` domain. Only the isolated test app changes. The workflow checks the effective allowlist before emitting each notice.

When the withdrawal notice appears, reload the existing tab and retry sign-in with the same Cloudflare identity within six minutes. Confirm that Cloudflare denies the request and no resources are returned. A login prompt alone does not prove denial. Record the browser result separately from the automated policy checks. The workflow does not read your cookies or assert a browser result.

To verify a restart, open a recent API structured log and note its `StartupId` property. Run **Restart** on the API from **Resources** and check the command result. Within the next few traffic samples, open a newer API log and confirm that `StartupId` changed. The test samples every 30 seconds and records the UTC time when it observes a new process. Match that observation to the command and the log timestamps. An idle eviction can also change the identifier.

Try another identity in a separate browser profile and confirm denial. Let the workflow finish so it can remove the infrastructure and verify the result. A successful unattended job does not establish that interactive sign-in worked.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Token verifies but a service returns 403 | Token verification establishes that the token is active. Compare the failing API and account or zone against [feature permissions](../../getting-started/api-tokens/#dashboard-permissions). |
| CI cannot identify the deployer | Select `ExplicitUsers` with exact emails or `AccountMembers`. The default interactive policy depends on the user identity and account membership. |
| Dashboard login fails | Check the Zero Trust team domain, identity provider, selected account, exact email and Access application hostname. Retry in a new browser session after a policy change. |
| Page loads but the live connection fails | Check for an overlapping policy. Cloudflare documents a [WebSocket limitation](https://developers.cloudflare.com/workers/configuration/cloudflare-access/) with Worker-level Access. Use the managed hostname-based application. |
| Domain or Access conflict | Confirm ownership and the old hostname. Check the zone, DNS and certificate status. Resolve overlapping Access applications with the administrator before retrying. |
| Image resolution or build fails | Check Microsoft registry connectivity, version availability, Linux AMD64 Docker support and the Wrangler version. Remove an unavailable exact pin to use the default policy. |
| Empty state or console | Verify the selected environment, `LiveResources`, read-token scopes, Workers Logs settings and the [polling interval](../resources/). Local emulators and deployment parameters are excluded. |
| No structured logs or traces | Check instrumentation, exporter endpoint, service name, Worker sampling, and the [automatic configuration rules](../telemetry/). Make a new request after any restart. |
| OTLP request fails | Verify the ingestion hostname, signal path, bearer key and content type. Reduce batch size for 413. Back off on 429 or 503 and check container readiness. |
| Restart unavailable | Verify a supported managed container, `AllowRestart`, current live metadata, the signing key and the deployed version of the application's Worker. |

Changing the Access policy or session settings briefly blocks new logins to this Dashboard. The deployment verifies the app-specific block, requests revocation of the old sessions and restores only the requested allowlist. If the update stops during revocation, rerun the same deployment to resume. Unchanged settings leave existing sessions alone.

When requesting help, share the operation, version, resource type and sanitized error. Keep tokens, user emails, connection strings, exported telemetry, publish directories and unredacted logs private.
