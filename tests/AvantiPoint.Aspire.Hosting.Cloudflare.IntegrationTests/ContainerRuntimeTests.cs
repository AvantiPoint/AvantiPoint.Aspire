using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing.Generators;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests;

public class ContainerRuntimeTests
{
    [Fact]
    public async Task Generated_Worker_Reads_Current_Bindings_On_Each_Startup_And_Rejects_Invalid_Configuration()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = WorkerShimGenerator.GenerateWorker("ApiContainer", "API_CONTAINER", 8080, "10m",
            new(["ConnectionStrings__uploads", "FEATURE_FLAG"], true));
        // Run the generated ES module in Node. Only the Cloudflare runtime import is stubbed.
        var module = worker.Replace("@cloudflare/containers",
            "data:text/javascript,export class Container {} export function getContainer(binding) { return binding; }",
            StringComparison.Ordinal);
        var test = """
            import assert from 'node:assert/strict';
            const bindings = { FEATURE_FLAG: "enabled", ConnectionStrings__uploads: "first", PRIVATE_KEY: "unrelated" };
            const first = new ApiContainer({}, bindings);
            assert.deepEqual({ ...first.envVars }, {
              FEATURE_FLAG: "enabled",
              ConnectionStrings__uploads: "first",
              ASPNETCORE_FORWARDEDHEADERS_ENABLED: "true"
            });
            const second = new ApiContainer({}, { ...bindings, ConnectionStrings__uploads: "rotated" });
            assert.equal(second.envVars.ConnectionStrings__uploads, "rotated");
            assert.equal(second.envVars.FEATURE_FLAG, "enabled");
            assert.equal(first.envVars.ConnectionStrings__uploads, "first");
            for (const invalid of [undefined, null, { secret: "must-not-leak" }]) {
              assert.throws(() => new ApiContainer({}, { ...bindings, ConnectionStrings__uploads: invalid }), {
                message: "Missing Cloudflare container runtime binding: ConnectionStrings__uploads"
              });
            }
            """;

        var directory = Directory.CreateTempSubdirectory("cloudflare-worker-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "worker.mjs"), module + Environment.NewLine + test, ct);
            var result = await CliRunner.RunAsync("node", ["worker.mjs"], directory.FullName, cancellationToken: ct);
            Assert.True(result.Success, result.StandardError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
