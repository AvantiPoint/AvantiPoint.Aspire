# Cloudflare Dashboard implementation and verification

The deployment target is the official Aspire Dashboard with a private gRPC companion inside the same Cloudflare Container. The public browser and telemetry endpoints use independent authentication. The existing Cloudflare environment controls the lifecycle.

| Goal | Implementation checks | Evidence to collect |
| --- | --- | --- |
| 1. Research | [x] Review Azure Container Apps, Dashboard, v17 proto, Cloudflare APIs | [x] Five resources rendered on 17.0.1 |
| 2. Developer experience | [x] Default-on, opt-out, options, no local provisioning | [x] C# compilation and generated TypeScript static checks |
| 3. Deployment | [x] Singleton, readiness, recovery, domains, TLS, WebSockets and deployment output | [ ] Publish, redeploy and destroy |
| 4. Versions | [x] Match servicing line, exact and latest stable, historical MCR and pinned digests | [x] Official 13.6.0 and 17.0.1 images rendered five resources each |
| 5. Access | [x] Cloudflare identity, three policies, CI and account tokens, JWT, preview and alternate routes | [ ] Boundary tests and isolated sign-in |
| 6. Telemetry | [x] Service Defaults, protected OTLP, native exports, rotation and forwarding | [x] Logs, metrics and traces rendered. Matched 112 logs, 18 traces and 11 instruments to the API resource. |
| 7. Resource Service | [x] Live inventory, all provider types, streams, relationships, logs, restart | [x] Real gRPC client and browser, relationships and masked environment |
| 8. Security | [x] Least privilege, secret separation, sanitization, ownership and isolation | [x] Negative tests and artifact inspection |
| 9. Reliability | [x] Bounds, ephemeral retention, retries, cleanup, idempotence, partial failures | [x] Lifecycle regression tests |
| 10. End-to-end | [x] Official container, UI, traffic, gated cloud test and cleanup | [ ] Record actual execution separately from simulated coverage |
| 11. Repository quality | [x] API guides, samples, migration, permissions, troubleshooting, CI, NuGet | [x] Docs, external package consumer and offline CLI publish (simulated registry and account) |
| 12. Acceptance | [ ] Audit the complete developer journey and remaining limitations | [ ] Record verified outcomes before release |

## Contract references

- [Aspire Dashboard service protocol](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting/Dashboard/proto/dashboard_service.proto)
- [Azure Container Apps deployment integration](https://github.com/microsoft/aspire/blob/v17.0.2/src/Aspire.Hosting.Azure.AppContainers/AzureContainerAppEnvironmentResource.cs)
- [Container API](https://developers.cloudflare.com/containers/api/durable-object-container/), [Access for Workers](https://developers.cloudflare.com/workers/configuration/cloudflare-access/), [Cloudflare identity](https://developers.cloudflare.com/changelog/post/2026-05-19-cloudflare-as-identity-provider/), [Workers OpenTelemetry exports](https://developers.cloudflare.com/workers/observability/opentelemetry-export/)
