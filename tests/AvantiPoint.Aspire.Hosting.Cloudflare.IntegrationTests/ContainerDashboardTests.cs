using System.Text.Json;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing.Generators;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests;

public class ContainerDashboardTests
{
    [Fact]
    public async Task Generated_application_Worker_configures_OTLP_and_requires_a_fresh_per_worker_restart_signature()
    {
        var ct = TestContext.Current.CancellationToken;
        var telemetry = ContainerTelemetry.Create(new Uri("https://otlp.example.org"), "api", "shop", "staging");
        var module = WorkerShimGenerator.GenerateWorker("ApiContainer", "API_CONTAINER", 8080, "10m",
            new ContainerBindings(["OTEL_RESOURCE_ATTRIBUTES"], false, telemetry, "api-worker"));
        var secrets = ContainerTelemetry.CreateSecrets("account", "api-worker", true, "ingest-test", true, "root-command-test");
        Assert.DoesNotContain("root-command-test", module);
        Assert.DoesNotContain("ingest-test", module);
        Assert.DoesNotContain(secrets[ContainerTelemetry.RestartSecret], module);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            // Stub only the Cloudflare isolation boundary. Exercise the generated Worker
            // with Node's real WebCrypto and an independent client signing implementation.
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "containers.mjs"), """
                export class Container {
                  constructor(ctx) { this.ctx = ctx; this.events = []; }
                  async destroy() { this.events.push('destroy'); }
                  async startAndWaitForPorts() {
                    this.events.push('start');
                    if (this.pendingRelease) {
                      this.pendingRelease = false;
                      throw new Error('Scheduler releasing prior instance');
                    }
                  }
                }
                export function getContainer(stub) { return stub; }
                """, ct);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "worker.mjs"),
                module.Replace("@cloudflare/containers", "./containers.mjs", StringComparison.Ordinal), ct);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "probe.mjs"), $$"""
                import assert from 'node:assert/strict';
                import { createHmac } from 'node:crypto';
                import worker, { ApiContainer } from './worker.mjs';

                const data = new Map();
                const ctx = { storage: { transaction: fn => fn({ get: k => data.get(k), put: (k,v) => data.set(k,v) }) } };
                const env = { ...{{JsonSerializer.Serialize(secrets)}}, OTEL_RESOURCE_ATTRIBUTES: "service.namespace=custom,region=eu" };
                const instance = env.API_CONTAINER = new ApiContainer(ctx, env);
                assert.equal(instance.envVars.OTEL_EXPORTER_OTLP_PROTOCOL, "http/protobuf");
                assert.equal(instance.envVars.OTEL_EXPORTER_OTLP_ENDPOINT, "https://otlp.example.org/");
                assert.equal(instance.envVars.OTEL_EXPORTER_OTLP_HEADERS, "Authorization=Bearer%20ingest-test");
                assert.equal(instance.envVars.OTEL_SERVICE_NAME, "api");
                assert.match(instance.envVars.OTEL_RESOURCE_ATTRIBUTES, /deployment.environment.name=staging/);
                assert.match(instance.envVars.OTEL_RESOURCE_ATTRIBUTES, /service.namespace=custom/);
                assert.doesNotMatch(instance.envVars.OTEL_RESOURCE_ATTRIBUTES, /service.namespace=shop/);
                assert.equal(instance.envVars.ASPIRE_CF_RESTART_KEY, undefined);
                assert.equal(instance.envVars.ASPIRE_CF_OTLP_TOKEN, undefined);

                const now = Math.floor(Date.now()/1000);
                const nonce = "1234567890abcdef1234567890abcdef";
                async function restart(name, time = now, scheme = "https", method = "POST") {
                  const key = createHmac("sha256", "root-command-test").update("account\n"+name).digest();
                  const signature = createHmac("sha256", key).update(name+"\n"+time+"\n"+nonce).digest("hex");
                  const headers = { "X-Aspire-Timestamp": String(time), "X-Aspire-Nonce": nonce, "X-Aspire-Signature": signature };
                  return (await worker.fetch(new Request(scheme+"://api.example.org/_aspire/restart", { method, headers }), env)).status;
                }
                assert.equal(await restart("wrong-worker"), 403);
                assert.equal(await restart("api-worker", now-1000), 403);
                assert.equal(await restart("api-worker", now, "http"), 403);
                assert.equal(await restart("api-worker", now, "https", "GET"), 403);
                assert.deepEqual(instance.events, []);
                instance.pendingRelease = true;
                assert.equal(await restart("api-worker"), 204);
                assert.deepEqual(instance.events, ["destroy", "start", "start"]);
                env.API_CONTAINER = new ApiContainer(ctx, env);
                assert.equal(await restart("api-worker"), 409);
                assert.deepEqual(env.API_CONTAINER.events, []);
                """, ct);
            var run = await CliRunner.RunAsync("node", ["probe.mjs"], directory.FullName, cancellationToken: ct);
            Assert.True(run.Success, run.StandardError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
