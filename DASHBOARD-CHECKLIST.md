# Cloudflare Dashboard implementation and verification

The deployment target is the official Aspire Dashboard with a private gRPC companion inside the same Cloudflare Container. The public browser and telemetry endpoints use independent authentication. The existing Cloudflare environment controls the lifecycle.

| Goal | Implementation checks | Verification |
| --- | --- | --- |
| 1. Research | [x] Review Azure Container Apps, Dashboard, v17 proto, Cloudflare APIs | [x] Five resources rendered on 17.0.1 |
| 2. Developer experience | [x] Default-on, opt-out, options, no local provisioning | [x] C# compilation and generated TypeScript checks including hosted RPC |
| 3. Deployment | [x] Singleton, readiness, recovery, domains, TLS, WebSockets and deployment output | [x] Packaged CLI publish and lifecycle simulations. [ ] Live Dashboard deployment, upgrade and destroy |
| 4. Versions | [x] Match servicing line, exact and latest stable, historical MCR and pinned digests | [x] Official 13.6.0 and 17.0.1 images rendered five resources each |
| 5. Access | [x] Cloudflare identity, three policies, CI and account tokens, JWT, preview and alternate routes | [x] JWT, policy, alternate route and request tests. [ ] Isolated sign-in and rejection |
| 6. Telemetry | [x] Service Defaults, protected OTLP, native exports, rotation and forwarding | [x] Logs, metrics and traces rendered. Matched 112 logs, 18 traces and 11 instruments to the API resource. |
| 7. Resource Service | [x] Live inventory, all provider types, streams, relationships, logs, restart | [x] Real gRPC client and browser, relationships and masked environment |
| 8. Security | [x] Least privilege, secret separation, sanitization, ownership and isolation | [x] Negative tests and artifact inspection |
| 9. Reliability | [x] Bounds, ephemeral retention, retries, cleanup, idempotence, partial failures | [x] Lifecycle regression tests |
| 10. End-to-end | [x] Official container, UI, traffic, gated cloud test and cleanup | [x] Local and cloud evidence separated below |
| 11. Repository quality | [x] API guides, samples, migration, permissions, troubleshooting, CI, NuGet | [x] Docs, external package consumer and offline CLI publish (simulated registry and account) |
| 12. Acceptance | [x] Audit the developer journey and limitations | [ ] Verify deployed Dashboard acceptance before release |

## Acceptance audit

- [x] The deployment pipeline owns the Dashboard. The local AppHost keeps Aspire's normal Dashboard. Opt-out, named environments, explicit versions, custom domains, policies, lifecycle and telemetry options are available to C# and generated TypeScript AppHosts.
- [x] An external AppHost consumed the NuGet package and executed `aspire publish` with controlled account and registry responses. The resulting context includes the pinned image, service runtime, isolated inventory, Worker, OTLP facade and locked publish configuration. It excludes runtime credentials.
- [x] Real Microsoft Dashboard containers displayed the inventory across gRPC. Browser checks covered resource details, relationships, masked environment fields, Blazor and real application traffic. The 17.0.2 SDK Dashboard also displayed a streamed and redacted console and confirmed a signed restart request against an intercepted Cloudflare HTTP client.
- [x] Deployment tests cover policy reconciliation, service credentials, Worker ownership, DNS conflicts, rate limits, retries, interruption, rollouts and ordered removal. Worker tests use signed test identities. The authoritative service data comes from deployed resource IDs and Cloudflare APIs. Missing observations stay unknown.
- [x] The existing [cloud integration checks](https://github.com/AvantiPoint/AvantiPoint.Aspire/actions/runs/50333812224) verified isolated Worker and R2 deployments and removal. These checks explicitly opt out of the Dashboard.
- [ ] Use the [isolated deployment workflow](.github/workflows/dashboard-integration.yml) with uniquely named test resources in the existing nonproduction integration account. Verify the deployed Access application, real Cloudflare identity, denied identity and alternate hosts, Blazor reconnection, provider state, console logs, OTLP and native exports. Confirm stable IDs on redeploy, image upgrade and cleanup. The gate includes an instrumented .NET container, a native Worker, a private forwarding binding, an isolated receipt collector, read-token discovery, restart signature and replay checks. It compares live Access, container and Durable Object namespace IDs across all three deployments and checks for an updated Dashboard image reference on upgrade. Confirm the restart command in the signed-in UI as well. Record results independently of the local fixtures.

The Microsoft Dashboard retains bounded diagnostics in memory. A restart or idle eviction drops history. Additional OTLP forwarding is best effort. Restart is available only for deliberately enrolled application containers and requires an independent signing key. The Worker enforces Access for every browser request. Resource Service commands share the authorized Dashboard audience.

## Contract references

- [Aspire Dashboard service protocol](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting/Dashboard/proto/dashboard_service.proto)
- [Azure Container Apps deployment integration](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting.Azure.AppContainers/AzureContainerAppEnvironmentResource.cs)
- [Container API](https://developers.cloudflare.com/containers/api/durable-object-container/), [Access for Workers](https://developers.cloudflare.com/workers/configuration/cloudflare-access/), [Cloudflare identity](https://developers.cloudflare.com/changelog/post/2026-05-19-cloudflare-as-identity-provider/), [Workers OpenTelemetry exports](https://developers.cloudflare.com/workers/observability/opentelemetry-export/)
