# Cloudflare Dashboard implementation and verification

The deployment target is the official Aspire Dashboard with a private gRPC companion inside the same Cloudflare Container. The public browser and telemetry endpoints use independent authentication. The existing Cloudflare environment controls the lifecycle.

| Goal | Implementation checks | Verification |
| --- | --- | --- |
| 1. Research | [x] Review Azure Container Apps, Dashboard, v17 proto, Cloudflare APIs | [x] Five resources rendered on 17.0.1 |
| 2. Developer experience | [x] Default-on, opt-out, options, no local provisioning | [x] C# compilation and generated TypeScript checks including hosted RPC |
| 3. Deployment | [x] Singleton, readiness, recovery, domains, TLS, WebSockets and deployment output | [x] Packaged CLI publish, live deployment, repeat deployment, image upgrade and verified destroy |
| 4. Versions | [x] Match servicing line, exact and latest stable, historical MCR and pinned digests | [x] Official 13.6.0 and 17.0.1 images rendered five resources each |
| 5. Access | [x] Cloudflare identity, three policies, CI and account tokens, JWT, preview and alternate routes | [x] JWT, policy, alternate route and request tests. [x] Live anonymous challenge and WebSocket protection. [ ] Interactive sign-in and denied second identity |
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
- [x] The [live Cloudflare run on 5e34291](https://github.com/AvantiPoint/AvantiPoint.Aspire/actions/runs/50401300176) used a standalone Aspire 17.0.2 AppHost and unique test resources. It deployed Dashboard 17.0.0 twice and upgraded to 17.0.1. The Access application ID, container application IDs and Durable Object namespace IDs remained stable. The Dashboard image changed on upgrade.
- [x] All three deployments challenged anonymous browser, static asset and WebSocket requests. They rejected invalid OTLP credentials and accepted authenticated JSON logs, traces and metrics. A private forwarding binding recorded receipt flags after the Dashboard accepted automatic .NET logs, metrics and traces and native Worker logs and traces. The read credential discovered the deployed Worker and container. A signed restart changed the API startup ID. Unsigned and replayed commands were rejected. Destroy verified removal of the test Workers, both containers, registry tags, Access app and destinations.
- [ ] Complete the interactive portion of the [isolated deployment workflow](.github/workflows/integration.yml). The browser reached Cloudflare consent. Verify sign-in, rejection of a second identity, alternate hostnames, Blazor reconnection, provider state, console logs, correlated telemetry and restart through the signed-in UI. The automated checks above do not prove these browser results.

The Microsoft Dashboard retains bounded diagnostics in memory. A restart or idle eviction drops history. Additional OTLP forwarding is best effort. Restart is available only for deliberately enrolled application containers and requires an independent signing key. The Worker enforces Access for every browser request. Resource Service commands share the authorized Dashboard audience.

## Contract references

- [Aspire Dashboard service protocol](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting/Dashboard/proto/dashboard_service.proto)
- [Azure Container Apps deployment integration](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting.Azure.AppContainers/AzureContainerAppEnvironmentResource.cs)
- [Container API](https://developers.cloudflare.com/containers/api/durable-object-container/), [Access for Workers](https://developers.cloudflare.com/workers/configuration/cloudflare-access/), [Cloudflare identity](https://developers.cloudflare.com/changelog/post/2026-05-19-cloudflare-as-identity-provider/), [Workers OpenTelemetry exports](https://developers.cloudflare.com/workers/observability/opentelemetry-export/)
