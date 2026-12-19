namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests.Live;

using System.Net;
using global::Aspire.DashboardService.Proto.V1;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using Microsoft.Extensions.Configuration;
using Xunit;

public sealed class AzureContainerAppProbeTests
{
    private const string Origin = "https://api.bluehill-f1912ca7.eastus2.azurecontainerapps.io";
    private const string Reader = "test-read-only-credential";
    private const string SigningKey = "independent-management-signing-key";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static readonly DashboardResource Azure = new()
    {
        Name = "azure", Type = "AzureContainerAppEnvironment"
    };

    private static readonly DashboardResource Api = new()
    {
        Name = "api", Type = "AzureContainerApp", Parent = Azure.Name,
        Endpoints = new() { ["https"] = Origin },
        Properties = new() { ["health.path"] = "/health", ["service.name"] = "other", ["connectionString"] = "hidden" },
        EnvironmentVariableNames = ["API_KEY"]
    };

    private static IConfiguration Configuration(bool live = true) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CF_DASHBOARD_ACCOUNT_ID"] = "0123456789abcdef0123456789abcdef",
            ["CF_DASHBOARD_APPLICATION"] = "store",
            ["CF_DASHBOARD_ENVIRONMENT"] = "stage",
            ["CF_DASHBOARD_READ_TOKEN"] = live ? Reader : null,
            ["CF_DASHBOARD_COMMAND_TOKEN"] = SigningKey,
            ["CF_DASHBOARD_ALLOW_RESTART"] = "true",
            ["Dashboard:ResourceServiceClient:ApiKey"] = ResourceEndpoint.Key
        }).Build();

    private static CloudflareResourceSource Source(HttpClient http, DashboardResource resource, bool live = true) =>
        new(http, new LiveSettings(Configuration(live), new DashboardInventory("store", "stage", [Azure, resource])),
            TimeProvider.System);

    [Fact]
    public async Task Azure_resources_are_correlated_and_read_only_without_leaking_probe_data()
    {
        var probes = 0;
        using var http = new HttpClient(new ReadHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Origin + "/health", request.RequestUri!.AbsoluteUri);
            Assert.Empty(request.Headers);
            Interlocked.Increment(ref probes);
            return new(HttpStatusCode.OK) { Content = new StringContent("hidden response") };
        }));
        var source = Source(http, Api);
        var resources = await source.GetSnapshotAsync(Cancellation);
        var environment = Assert.Single(resources, row => row.Name == "azure");
        Assert.Null(environment.State);
        Assert.Null(environment.Health);
        var snapshot = Assert.Single(resources, row => row.Name == "api");
        var mapper = new DashboardResourceMapper(ResourceServerOptions.Read(Configuration()));
        var mapped = mapper.Map(snapshot, resources.ToDictionary(r => r.Name, mapper.GetName));
        Assert.Equal("api", mapped.Name);
        Assert.Equal("api", Assert.Single(mapped.Properties, p => p.Name == "service.name").Value.StringValue);
        Assert.Equal("azure", Assert.Single(mapped.Relationships, r => r.Type == "Parent").ResourceName);
        Assert.Equal(Origin + "/", Assert.Single(mapped.Urls).FullUrl);
        Assert.Equal("HTTP 200", mapped.State);
        Assert.Equal("HTTPS probe", Assert.Single(mapped.HealthReports).Key);
        Assert.Equal(HealthStatus.Healthy, Assert.Single(mapped.HealthReports).Status);
        Assert.False(Assert.Single(mapped.Environment).HasValue);
        Assert.DoesNotContain("hidden", mapped.ToString());
        Assert.DoesNotContain("/health", mapped.ToString());
        Assert.Empty(mapped.Commands);
        Assert.False(mapper.CanRestart(snapshot with { Commands = ["restart"] }));
        Assert.False(await source.ExecuteAsync("api", "restart", Cancellation));
        await foreach (var _ in source.WatchLogsAsync("api", true, Cancellation))
            Assert.Fail("Azure resources must never query Workers Logs.");
        Assert.Same(resources, await source.GetSnapshotAsync(Cancellation));
        Assert.Equal(1, probes);
    }

    [Theory]
    [InlineData(204, "Healthy")]
    [InlineData(302, null)]
    [InlineData(401, null)]
    [InlineData(404, null)]
    [InlineData(429, null)]
    [InlineData(503, "Unhealthy")]
    public async Task Http_observations_do_not_imply_a_replica_state(int status, string? health)
    {
        using var http = new HttpClient(new ReadHandler(request =>
        {
            Assert.Equal(Origin + "/live/ready", request.RequestUri!.AbsoluteUri);
            return new((HttpStatusCode)status) { Headers = { Location = new Uri("https://invalid.example/") } };
        }));
        var source = Source(http, Api with
        {
            Endpoints = new() { ["https"] = Origin + ":443/" },
            Properties = new() { ["health.path"] = "/live/ready" }
        });
        var api = Assert.Single(await source.GetSnapshotAsync(Cancellation), row => row.Name == "api");
        Assert.Equal($"HTTP {status}", api.State);
        Assert.Equal(health, api.Health);
    }

    [Theory]
    [InlineData("http://api.azurecontainerapps.io")]
    [InlineData("https://azurecontainerapps.io")]
    [InlineData("https://api.azurecontainerapps.io.invalid")]
    [InlineData("https://api-azurecontainerapps.io")]
    [InlineData("https://api..azurecontainerapps.io")]
    [InlineData("https://-api.azurecontainerapps.io")]
    [InlineData("https://api.azurecontainerapps.io:8443")]
    [InlineData("https://user:password@api.azurecontainerapps.io")]
    [InlineData("https://localhost")]
    [InlineData("https://" + Reader + ".azurecontainerapps.io")]
    [InlineData(Origin + "?key=foo")]
    [InlineData(Origin + "#fragment")]
    [InlineData(Origin + "/path")]
    public async Task Unsafe_origins_are_neither_probed_nor_listed(string origin)
    {
        using var http = new HttpClient(new ReadHandler(_ => throw new InvalidOperationException()));
        var source = Source(http, Api with { Endpoints = new() { ["https"] = origin } });
        var api = Assert.Single(await source.GetSnapshotAsync(Cancellation), row => row.Name == "api");
        Assert.Empty(api.Endpoints);
        Assert.Null(api.Health);
        Assert.Null(api.State);
    }

    [Theory]
    [InlineData(false, "/health")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, "https://other.azurecontainerapps.io/health")]
    [InlineData(true, "//other.azurecontainerapps.io/health")]
    [InlineData(true, @"/\example.org")]
    [InlineData(true, "/a/../b")]
    [InlineData(true, "/%2fexample.org")]
    [InlineData(true, "/health?key=hidden")]
    [InlineData(true, "/" + SigningKey)]
    public async Task Live_mode_and_an_explicit_safe_probe_path_are_required(bool live, string? path)
    {
        using var http = new HttpClient(new ReadHandler(_ => throw new InvalidOperationException()));
        var source = Source(http, Api with { Properties = path is null ? [] : new() { ["health.path"] = path } }, live);
        var api = Assert.Single(await source.GetSnapshotAsync(Cancellation), row => row.Name == "api");
        Assert.Equal(Origin, api.Endpoints["https"]);
        Assert.Null(api.Health);
        Assert.Null(api.State);
    }

    [Fact]
    public void Health_paths_accept_the_origin_root_and_limit_segment_length()
    {
        Assert.True(AzureContainerAppEndpoint.IsHealthPath("/"));
        Assert.True(AzureContainerAppEndpoint.IsHealthPath("/" + new string('a', 127)));
        Assert.False(AzureContainerAppEndpoint.IsHealthPath("/" + new string('a', 128)));
    }

    [Fact]
    public async Task Network_errors_are_unknown_and_cancellation_propagates()
    {
        using var http = new HttpClient(new ReadHandler(_ => throw new HttpRequestException("sensitive details")));
        var api = Assert.Single(await Source(http, Api).GetSnapshotAsync(Cancellation), row => row.Name == "api");
        Assert.Null(api.State);
        Assert.Null(api.Health);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        using var cancelled = new HttpClient(new ReadHandler(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Source(cancelled, Api).GetSnapshotAsync(cancellation.Token));
    }
}
