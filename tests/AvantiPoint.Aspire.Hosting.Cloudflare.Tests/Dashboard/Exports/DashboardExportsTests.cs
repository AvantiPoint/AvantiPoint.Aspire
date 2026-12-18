using System.Text.Json.Nodes;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Exports;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Exports;

public class DashboardExportsTests : IDisposable
{
    private readonly ObservabilityHandler _handler = new();
    private readonly HttpClient _http;
    private readonly DashboardExports _exports;

    public DashboardExportsTests()
    {
        _http = new HttpClient(_handler) { BaseAddress = new Uri("https://api.cloudflare.com/") };
        _exports = new DashboardExports(new DashboardApiClient(_http, "deployment-token"), _http);
    }

    public void Dispose() => _http.Dispose();

    private static DashboardDeployment Deployment(string? directory = null, bool enabled = true) => new()
    {
        AccountId = "account",
        WorkerName = "dash-test",
        IngestionEndpoint = new Uri("https://test-otlp.example.com"),
        TelemetryToken = "ingestion-secret",
        TelemetryEnabled = enabled,
        ExportWorkerTelemetry = true,
        WorkerNames = ["app", "app", "dash-test", "dash-test-otlp"],
        WorkerDirectories = directory is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["app"] = directory },
    };

    [Theory]
    [InlineData(200)]
    [InlineData(302)]
    [InlineData(403)]
    public async Task Refuses_to_attach_or_send_credentials_to_an_unverified_receiver(int status)
    {
        _handler.AnonymousStatus = (System.Net.HttpStatusCode)status;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _exports.EnsureAsync(Deployment(), TestContext.Current.CancellationToken));
        Assert.Empty(_handler.Destinations);
        Assert.Equal(0, _handler.AuthenticatedProbes);
    }

    [Fact]
    public async Task Reconcile_merges_settings_rotates_bearer_and_cleans_up_only_owned_destinations()
    {
        var ct = TestContext.Current.CancellationToken;
        var deployment = Deployment();
        await _exports.EnsureAsync(deployment, ct);
        Assert.Equal(2, _handler.Destinations.Count);
        Assert.Equal(2, _handler.AuthenticatedProbes);
        var settings = _handler.Worker["observability"]!;
        foreach (var signal in new[] { "logs", "traces" })
        {
            var destination = _handler.Destinations.Single(d => d["name"]!.GetValue<string>().EndsWith("-" + signal, StringComparison.Ordinal));
            var config = destination["configuration"]!;
            Assert.Equal("opentelemetry-" + signal, config["logpushDataset"]!.GetValue<string>());
            Assert.Equal("https://test-otlp.example.com/v1/" + signal, config["url"]!.GetValue<string>());
            Assert.True(settings[signal]!["enabled"]!.GetValue<bool>());
            Assert.Equal(destination["name"]!.GetValue<string>(), settings[signal]!["destinations"]!.AsArray()[^1]!.GetValue<string>());
        }
        Assert.Equal(0.2, settings["logs"]!["head_sampling_rate"]!.GetValue<double>());
        Assert.False(settings["traces"]!["persist"]!.GetValue<bool>());
        Assert.Equal("existing", settings["logs"]!["destinations"]![0]!.GetValue<string>());
        Assert.DoesNotContain(_handler.Requests, r => r.Contains("dash-test", StringComparison.Ordinal));
        deployment.TelemetryToken = "ingestion-secret-rotated";
        await _exports.EnsureAsync(deployment, ct);
        Assert.Equal(2, _handler.Destinations.Count);
        Assert.All(_handler.Destinations, d =>
        {
            var header = Assert.Single(d["configuration"]!["headers"]!.AsObject());
            Assert.Equal("Authorization", header.Key, ignoreCase: true);
            Assert.Equal("Bearer ingestion-secret-rotated", header.Value!.GetValue<string>());
        });
        Assert.Single(_handler.Requests, r => r == "PATCH /accounts/account/workers/scripts/app/script-settings");

        await _exports.DeleteAsync(deployment, ct);
        await _exports.DeleteAsync(deployment, ct);
        Assert.Empty(_handler.Destinations);
        var remaining = _handler.Worker["observability"]!;
        Assert.Equal("existing", Assert.Single(remaining["logs"]!["destinations"]!.AsArray())!.GetValue<string>());
        Assert.Empty(remaining["traces"]!["destinations"]!.AsArray());
    }

    [Fact]
    public async Task Disabled_telemetry_makes_no_requests()
    {
        await _exports.EnsureAsync(Deployment(enabled: false), TestContext.Current.CancellationToken);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Partial_creation_recovers_and_destroy_handles_already_deleted_script()
    {
        var ct = TestContext.Current.CancellationToken;
        var deployment = Deployment();
        _handler.FailCreateTrace = true;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => _exports.EnsureAsync(deployment, ct));
        Assert.DoesNotContain("ingestion-secret", failure.ToString());
        Assert.Single(_handler.Destinations);
        _handler.FailCreateTrace = false;
        await _exports.EnsureAsync(deployment, ct);
        Assert.Equal(2, _handler.Destinations.Count);
        _handler.WorkerDeleted = true;
        await _exports.DeleteAsync(deployment, ct);
        Assert.Empty(_handler.Destinations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Foreign_attachments_or_changed_endpoint_block_mutations(bool foreignScript)
    {
        var ct = TestContext.Current.CancellationToken;
        var deployment = Deployment();
        await _exports.EnsureAsync(deployment, ct);
        if (foreignScript)
            _handler.Destinations[1]["scripts"] = new JsonArray("unrelated");
        else
            _handler.Destinations[1]["configuration"]!["url"] = "https://foreign.example.com/v1/traces";
        _handler.Requests.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _exports.EnsureAsync(deployment, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _exports.DeleteAsync(deployment, ct));
        Assert.All(_handler.Requests, r => Assert.StartsWith("GET ", r));
    }

    [Theory]
    [InlineData("wrangler.jsonc", "{ /*test*/ \"name\":\"app\", \"observability\":{\"traces\":{\"enabled\":false}}, }")]
    [InlineData("wrangler.toml", "name='app'\n[observability]\nenabled=false\n[observability.logs]\nenabled=true")]
    public async Task Preserves_explicit_tracing_opt_out_and_source(string file, string config)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Join(directory.FullName, file);
            var ct = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(path, config, ct);
            await _exports.EnsureAsync(Deployment(directory.FullName), ct);
            Assert.EndsWith("-logs", Assert.Single(_handler.Destinations)["name"]!.GetValue<string>());
            Assert.False(_handler.Worker["observability"]!["traces"]!["enabled"]!.GetValue<bool>());
            Assert.Equal(config, await File.ReadAllTextAsync(path, ct));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
