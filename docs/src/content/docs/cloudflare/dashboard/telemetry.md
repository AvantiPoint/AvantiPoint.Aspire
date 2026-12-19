---
title: "Dashboard telemetry"
description: "Route OpenTelemetry logs, traces and metrics from Cloudflare Containers and Workers into Aspire, manage authentication keys and forward to a second backend."
---

The Dashboard has separate HTTPS endpoints for people and exporters. Browser traffic uses Cloudflare Access. The ingestion Worker accepts authenticated OTLP/HTTP traffic on the ingestion hostname. A browser session does not authorize an export.

## Application containers

With `TelemetryEnabled` and `AutomaticTelemetry` enabled, the integration configures managed application containers for OTLP over HTTP/protobuf. It sets the endpoint, protocol and authentication headers and supplies the Aspire resource name as `OTEL_SERVICE_NAME`. Resource attributes include the application namespace, deployment environment and Cloudflare platform.

Aspire links the resource to its telemetry using the service name and, when present, the instance ID. The generated configuration leaves `service.instance.id` unset for a single instance. An application that supplies its own `service.name` or `service.instance.id` can appear as a separate telemetry source.

The application must emit telemetry. For an Aspire service using Service Defaults, call `builder.AddServiceDefaults()` and check that it enables the OTLP exporter for the signals you need. For a custom OpenTelemetry setup, configure logging, tracing and metrics and enable the OTLP exporter. Send a request through an instrumented route to generate data. Filter by service name and use the trace ID to connect a request to its logs.

| Setting | Effect |
| --- | --- |
| `TelemetryEnabled = false` | Disable hosted telemetry ingestion. Resource inventory and Cloudflare console queries are independent. |
| `AutomaticTelemetry = false` | Leave application container exporter settings to the application. |
| `OverrideTelemetry = true` | Opt in to replacing conflicting AppHost exporter settings. Review the destination and any existing credentials before enabling. |
| `ExportWorkerTelemetry = false` | Skip Cloudflare's native Worker export integration. Container OTLP can still run. |

AppHost declarations beginning with `OTEL_EXPORTER_OTLP_`, plus `OTEL_SDK_DISABLED` or `OTEL_CONFIG_FILE`, suppress automatic exporter configuration by default. This keeps the Dashboard credential away from other collectors. If application code selects its own endpoint, turn off automatic configuration. Explicit service names and resource attributes remain [Worker bindings](../../guides/containers/#environment--configuration) that you must configure.

## Azure Container Apps

For apps enrolled with [`WithSharedDashboard`](../deployment/#share-with-azure-container-apps), the integration supplies the OTLP/HTTP protobuf endpoint and passes the authorization header through a secure Azure deployment parameter. Enable an OTLP exporter in the API, for example through Aspire Service Defaults. The service name defaults to the AppHost resource name. Resource attributes identify the application, environment and Azure platform.

Explicit exporter settings take precedence by default. If the API already sends data to another collector, decide whether to keep that configuration or use Dashboard [forwarding](#forwarding-and-retention). Keep deployment state private. For isolated tests, `aspire deploy --clear-cache` clears the selected environment's cache and avoids saving deployment state. Only use it with a dedicated test environment. Never place an OTLP credential in a Pages build variable or browser script.

In the [hybrid sample](https://github.com/AvantiPoint/AvantiPoint.Aspire/tree/master/samples/hybrid), a Worker calls the public Azure API and logs the request ID returned by the API. Search for that ID in **Structured logs** to compare both services. Use the API log's trace link to inspect the corresponding span. The request ID can link records even if the two exporters produced separate traces.

## Worker logs and traces

[Cloudflare's native export](https://developers.cloudflare.com/workers/observability/opentelemetry-export/) sends Worker **logs and traces** over OTLP/HTTP JSON. Application metrics require separate instrumentation. Enable the [observability permissions](../../getting-started/api-tokens/#dashboard-permissions) and make sure the ingestion hostname is reachable for Cloudflare's destination validation.

Before creating or updating a destination, the publisher sends empty OTLP requests directly to the ingestion route. The route must reject an anonymous request with HTTP 401 and return HTTP 200 with an empty JSON object for a valid credential. These checks do not start the Dashboard container or add telemetry. After those responses, the publisher skips Cloudflare's duplicate preflight on destination creation.

The integration creates account-level log and trace destinations and attaches them to eligible Workers after Wrangler deployment. It preserves additional destinations, sampling, persistence and explicit opt-outs in the Wrangler configuration. Dashboard infrastructure is excluded to avoid feeding its own activity back into itself. Set the top-level `name` in each Worker’s Wrangler configuration so deployment can identify its script. Allow several minutes for batched delivery. Check each signal’s sampling rate, the destination's delivery status and the Dashboard for fresh records from the deployed Worker. The list of attached scripts can lag behind the actual export.

## Other OTLP exporters

Set a dedicated `CLOUDFLARE_DASHBOARD_OTLP_KEY` in the deployment secret store if you need to configure external producers. Supply the matching value through the producer's secret store. Use the ingestion URL in the deployment output as the base endpoint and send an `Authorization: Bearer <key>` header. Standard OTLP/HTTP clients append the signal path to the base URL.

| Signal | HTTP POST path |
| --- | --- |
| Logs | `/v1/logs` |
| Traces | `/v1/traces` |
| Metrics | `/v1/metrics` |

Set the content type to `application/x-protobuf` or `application/json`. Use gzip or no compression. Do not point a gRPC exporter at the public endpoint. Keep credentials out of URLs and never expose the key in Pages or other browser code. Use `service.name` values matching the application resource names. Native Worker exports use the deployed script name.

## Credentials and rotation

If you omit the OTLP key, deployment derives one from the deployment credential and the generated Worker name. Changing either changes the derived key. For independent rotation and external producers, use explicit, cryptographically random keys of 32–256 characters drawn from letters, digits, period, underscore, tilde and hyphen.

1. Set `CLOUDFLARE_DASHBOARD_OTLP_PREVIOUS_KEY` to your existing explicit key and `CLOUDFLARE_DASHBOARD_OTLP_KEY` to a new value.
2. Redeploy. Move external producers to the new key and verify fresh records for each signal.
3. Remove the previous key from the deployment configuration and redeploy to revoke it.

Use distinct, single-line values for the deployment token, read token, restart key, ingestion keys and forwarding credential. The Dashboard's internal OTLP key is separate from the exporter credential.

## Forwarding and retention

To send a second copy to another OTLP/HTTP backend, set `ForwardUrl` to the HTTPS collector base URL. The integration appends each signal path. Set `CLOUDFLARE_DASHBOARD_FORWARD_AUTHORIZATION` to the collector's complete authorization header value if required. Do not use credentials in the URL, query parameters, fragments or either Dashboard hostname.

For an existing collector Worker on the same account, configure `ForwardWorker` with its deployed name. The Dashboard Worker sends accepted batches over a private [service binding](https://developers.cloudflare.com/workers/runtime-apis/bindings/service-bindings/) to the collector's `fetch` handler. No public collector hostname is necessary. Configure only one of `ForwardWorker` and `ForwardUrl`. Keep the collector outside this deployment and disable exports from the collector to this Dashboard to avoid recursion. Ensure it accepts OTLP/HTTP on the three signal paths. The same optional forwarding authorization header applies to both transports.

```csharp
cloudflare.WithDashboard(options => options.ForwardWorker = "telemetry-collector");
```

```typescript
await cloudflare.configureDashboard(async options => {
    await options.forwardWorker.set('telemetry-collector');
});
```

Forwarding is best effort after successful Dashboard ingestion. A forwarding failure can leave a record visible only in the Dashboard. For durable delivery requirements, use a collector with its own queue and retention policy. Review which data can leave the Cloudflare account before enabling forwarding.

### Default limits

| Setting | Default |
| --- | ---: |
| `MaxRequestBytes` | 4,194,304 |
| `MaxLogCount` | 10,000 |
| `MaxTraceCount` | 10,000 |
| `MaxMetricsCount` | 1,000 |
| `MaxConsoleLogCount` | 10,000 |
| `MaxAttributeLength` | 4,096 |
| `MaxAttributeCount` | 128 |

Set these options in the [Dashboard configuration](../deployment/#ci-deployments). `MaxRequestBytes` accepts 1–8,388,608 bytes. The other limits accept 1–1,000,000. Larger limits increase memory pressure. Keep exporter batches below the request limit and avoid high-cardinality dimensions. Records live in memory and can disappear on sleep, restart or rollout. See [operations and troubleshooting](../operations/) for cold starts, rejected exports and costs.
