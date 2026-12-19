namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests.Live;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using Microsoft.Extensions.Configuration;
using Xunit;

public sealed class CloudflareResourceSourceTests
{
    [Fact]
    public async Task Worker_requires_deployment_evidence_and_keeps_service_identity()
    {
        using var http = new HttpClient(new ReadHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/subdomain", StringComparison.Ordinal))
                return Result(new { enabled = false });
            Assert.EndsWith("/workers/scripts/store-api/deployments", request.RequestUri.AbsolutePath);
            return Result(new { deployments = new[] { new { created_on = "2026-12-18T10:00:00Z" } } });
        }));
        var resource = new DashboardResource
        {
            Name = "products", Type = "Worker", CloudflareId = "store-api",
            Properties = new() { ["service.name"] = "store-api" }
        };
        var source = new CloudflareResourceSource(http, Settings(resource), TimeProvider.System);
        var worker = Assert.Single(await source.GetSnapshotAsync(TestContext.Current.CancellationToken));
        Assert.Empty(worker.Endpoints);
        Assert.Equal("store-api", worker.Properties["service.name"]);
        Assert.Equal("Provisioned", worker.State);
        Assert.Contains("2026-12-18", worker.Properties["activeDeployment"]);
        Assert.Null(worker.Health);
        Assert.Empty(worker.Commands);
    }

    [Fact]
    public async Task Unresolved_or_missing_identities_never_discover_by_display_name()
    {
        using var http = new HttpClient(new ReadHandler(_ => throw new InvalidOperationException()));
        var source = new CloudflareResourceSource(http, Settings(Container with { CloudflareId = null }, true),
            TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;
        var product = Assert.Single(await source.GetSnapshotAsync(ct));
        Assert.Null(product.State);
        Assert.False(await source.ExecuteAsync("products", "restart", ct));
        await foreach (var line in source.WatchLogsAsync("products", true, ct))
            Assert.Fail("No console entries expected without a verified Worker name.");
    }

    [Theory]
    [InlineData("shop-prod-cloudflare-payments-processor-01", true)]
    [InlineData("token-exchange", true)]
    [InlineData("worker-" + Read, false)]
    [InlineData(Signing, false)]
    [InlineData(ResourceEndpoint.Key, false)]
    [InlineData("invalid.name", false)]
    public async Task Worker_correlation_uses_the_public_script_identity_without_exposing_credentials(
        string script, bool visible)
    {
        using var http = new HttpClient(new ReadHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/deployments", StringComparison.Ordinal)
                ? Result(new { deployments = new[] { new { id = "active" } } })
                : Result(new { enabled = false })));
        var resource = new DashboardResource
        {
            Name = "router", Type = "Worker", CloudflareId = script,
            Properties = new() { ["service.name"] = script, ["className"] = Signing }
        };
        var source = new CloudflareResourceSource(http, Settings(resource, allowRestart: true), TimeProvider.System);
        var snapshot = Assert.Single(await source.GetSnapshotAsync(TestContext.Current.CancellationToken));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CF_DASHBOARD_APPLICATION"] = "store",
            ["CF_DASHBOARD_ENVIRONMENT"] = "stage",
            ["CF_DASHBOARD_READ_TOKEN"] = Read,
            ["CF_DASHBOARD_COMMAND_TOKEN"] = Signing,
            ["Dashboard:ResourceServiceClient:ApiKey"] = ResourceEndpoint.Key
        }).Build();
        var mapper = new DashboardResourceMapper(ResourceServerOptions.Read(config));
        var mapped = mapper.Map(snapshot, new Dictionary<string, string> { [snapshot.Name] = mapper.GetName(snapshot) });
        Assert.Equal(visible ? script : "router", mapped.Name);
        Assert.Equal("router", mapped.DisplayName);
        Assert.Equal(mapped.Name, Assert.Single(mapped.Properties, p => p.Name == "service.name").Value.StringValue);
        Assert.DoesNotContain(Signing, mapped.ToString());
        if (!visible)
            Assert.DoesNotContain(script, mapped.ToString());
    }

    [Fact]
    public async Task Restart_rejects_different_worker_domains_and_missing_opt_in()
    {
        using var http = new HttpClient(new ReadHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("api.cloudflare.com", request.RequestUri!.Host);
            return request.RequestUri.AbsolutePath.Split('/').Last() switch
            {
                "domains" => Result(new[] { new { service = "other", hostname = "api.example.org" } }),
                "subdomain" => Result(new { enabled = false }),
                _ => Result(new[] { new { name = "store-api-productscontainer" } })
            };
        }));
        var ct = TestContext.Current.CancellationToken;
        var enabled = new CloudflareResourceSource(http, Settings(Container, true), TimeProvider.System);
        Assert.False(await enabled.ExecuteAsync("products", "restart", ct));
        var withoutOptIn = Container with { Properties = new() { ["containerApplication"] = "store-api-productscontainer" } };
        var disabled = new CloudflareResourceSource(http, Settings(withoutOptIn, true), TimeProvider.System);
        Assert.False(await disabled.ExecuteAsync("products", "restart", ct));
    }

    [Theory]
    [InlineData("shop", "shop-42.pages.dev", true)]
    [InlineData("different", "shop-42.pages.dev", false)]
    [InlineData("shop", "shop.pages.dev.example.org", false)]
    [InlineData("shop", "https://user:secret@shop.pages.dev", false)]
    [InlineData("shop", null, false)]
    public async Task Pages_uses_only_the_matching_project_subdomain(string name, string? subdomain, bool valid)
    {
        using var http = new HttpClient(new ReadHandler(_ => Result(new { name, subdomain })));
        var resource = new DashboardResource { Type = "Pages", Name = "web", CloudflareId = "shop" };
        var source = new CloudflareResourceSource(http, Settings(resource), TimeProvider.System);
        var current = Assert.Single(await source.GetSnapshotAsync(TestContext.Current.CancellationToken));
        if (valid)
            Assert.Equal("https://shop-42.pages.dev", current.Endpoints["pages.dev"]);
        else
            Assert.Empty(current.Endpoints);
        Assert.Empty(current.Commands);
    }

    [Theory]
    [InlineData("store-api", "store", true)]
    [InlineData("store-api", "store.evil.org", false)]
    [InlineData("store-api", "", false)]
    [InlineData("store.api", "store", false)]
    public async Task Workers_and_containers_expose_only_enabled_verified_development_domains(
        string script, string subdomain, bool valid)
    {
        var accountLookups = 0;
        var scriptLookups = 0;
        using var http = new HttpClient(new ReadHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/workers/subdomain", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref accountLookups);
                return Result(new { subdomain });
            }
            if (path.EndsWith("/subdomain", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref scriptLookups);
                return Result(new { enabled = true });
            }
            if (path.EndsWith("/deployments", StringComparison.Ordinal))
                return Result(new { deployments = new[] { new { id = "active" } } });
            return Result(new[] { new { name = "store-api-productscontainer" } });
        }));
        var worker = new DashboardResource { Type = "Worker", Name = "api", CloudflareId = script };
        var container = Container with { CloudflareId = script };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CF_DASHBOARD_APPLICATION"] = "store",
            ["CF_DASHBOARD_ENVIRONMENT"] = "stage",
            ["CF_DASHBOARD_ACCOUNT_ID"] = Account,
            ["CF_DASHBOARD_READ_TOKEN"] = Read
        }).Build();
        var settings = new LiveSettings(configuration, new DashboardInventory("store", "stage", [worker, container]));
        var source = new CloudflareResourceSource(http, settings, TimeProvider.System);
        var current = await source.GetSnapshotAsync(TestContext.Current.CancellationToken);
        Assert.All(current, item =>
        {
            if (valid)
                Assert.Equal("https://store-api.store.workers.dev", item.Endpoints["workers.dev"]);
            else
                Assert.False(item.Endpoints.ContainsKey("workers.dev"));
            Assert.Empty(item.Commands);
        });
        Assert.Equal("https://api.example.org", current[1].Endpoints["api"]);
        Assert.True(scriptLookups <= 1 && accountLookups <= 1);
    }

    private const string Account = "0123456789abcdef0123456789abcdef";
    private const string Signing = "independent-management-signing-key";
    private const string Read = "read-credential";
    private static readonly DashboardResource Container = new()
    {
        Name = "products", Type = "Container", CloudflareId = "store-api",
        Properties = new() { ["containerApplication"] = "store-api-productscontainer", ["allowsRestart"] = "true" },
        Endpoints = new() { ["api"] = "https://api.example.org/products?access_token=hidden" },
        EnvironmentVariableNames = ["ConnectionStrings__uploads"]
    };

    private static LiveSettings Settings(DashboardResource resource, bool allowRestart = false, string? token = Read)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CF_DASHBOARD_APPLICATION"] = "store",
            ["CF_DASHBOARD_ENVIRONMENT"] = "stage",
            ["CF_DASHBOARD_ACCOUNT_ID"] = Account,
            ["CF_DASHBOARD_READ_TOKEN"] = token,
            ["CF_DASHBOARD_COMMAND_TOKEN"] = Signing,
            ["CF_DASHBOARD_ALLOW_RESTART"] = allowRestart.ToString()
        }).Build();
        return new LiveSettings(configuration, new DashboardInventory("store", "stage", [resource]));
    }

    private static HttpResponseMessage Result(object result) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { success = true, result })
    };

    [Fact]
    public void Manifest_for_another_environment_is_rejected()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CF_DASHBOARD_APPLICATION"] = "store",
            ["CF_DASHBOARD_ENVIRONMENT"] = "stage"
        }).Build();
        Assert.Throws<InvalidDataException>(() => new LiveSettings(configuration,
            new DashboardInventory("store", "prod", [Container])));
    }

    [Theory]
    [InlineData("R2", "r2/buckets/data", "name")]
    [InlineData("D1", "d1/database?name=data", "name")]
    [InlineData("KV", "storage/kv/namespaces?per_page=100&page=1", "title")]
    [InlineData("Queue", "queues?name=data", "queue_name")]
    [InlineData("Vectorize", "vectorize/v2/indexes/data", "name")]
    [InlineData("Hyperdrive", "hyperdrive/configs", "name")]
    [InlineData("AIGateway", "ai-gateway/gateways/data", "id")]
    [InlineData("Pages", "pages/projects/data", "name")]
    public async Task Reads_only_exact_identity_and_projects_allowlisted_values(string type, string path, string key)
    {
        var count = 0;
        using var http = new HttpClient(new ReadHandler(req =>
        {
            count++;
            Assert.Equal($"https://api.cloudflare.com/client/v4/accounts/{Account}/{path}", req.RequestUri!.AbsoluteUri);
            Assert.Equal($"Bearer {Read}", req.Headers.Authorization!.ToString());
            var row = new Dictionary<string, string> { [key] = "data", ["password"] = "hidden" };
            return type is "D1" or "KV" or "Queue" or "Hyperdrive"
                ? Result(new[] { new Dictionary<string, string> { [key] = "other" }, row }) : Result(row);
        }));
        var source = new CloudflareResourceSource(http, Settings(new DashboardResource
        {
            Name = "resource", Type = type, CloudflareId = "data",
            Properties = new() { ["password"] = "hidden" }
        }), TimeProvider.System);
        var calls = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => source.GetSnapshotAsync(TestContext.Current.CancellationToken)));
        var current = Assert.Single(calls[0]);
        Assert.Equal("Provisioned", current.State);
        Assert.Null(current.Health);
        Assert.DoesNotContain("hidden", current.Properties.Values);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Missing_permission_does_not_fake_health_or_leak_errors()
    {
        using var http = new HttpClient(new ReadHandler(_ => new(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("secret diagnostics")
        }));
        var source = new CloudflareResourceSource(http, Settings(Container, true), TimeProvider.System);
        var snapshot = Assert.Single(await source.GetSnapshotAsync(TestContext.Current.CancellationToken));
        Assert.Null(snapshot.Health);
        Assert.Null(snapshot.State);
        Assert.Empty(snapshot.Commands);
        Assert.Equal("[redacted]", snapshot.Environment["ConnectionStrings__uploads"]);
        Assert.Equal("https://api.example.org", snapshot.Endpoints["api"]);
    }

    [Fact]
    public async Task Restart_requires_explicit_management_and_named_resource()
    {
        using var http = new HttpClient(new ReadHandler(_ => throw new InvalidOperationException()));
        var ct = TestContext.Current.CancellationToken;
        var readOnly = new CloudflareResourceSource(http, Settings(Container), TimeProvider.System);
        Assert.False(await readOnly.ExecuteAsync("products", "restart", ct));
        var enabled = new CloudflareResourceSource(http, Settings(Container, true), TimeProvider.System);
        Assert.False(await enabled.ExecuteAsync("other", "restart", ct));
        Assert.False(await enabled.ExecuteAsync("products", "delete", ct));
    }

    [Fact]
    public async Task Signed_restart_is_bound_to_the_inventory_worker_and_does_not_forward_credentials()
    {
        int writes = 0;
        using var http = new HttpClient(new ReadHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                writes++;
                Assert.Equal("https://api.example.org/_aspire/restart", req.RequestUri!.AbsoluteUri);
                Assert.Null(req.Headers.Authorization);
                Assert.DoesNotContain(Signing, req.Headers.ToString(), StringComparison.Ordinal);
                var timestamp = Assert.Single(req.Headers.GetValues("X-Aspire-Timestamp"));
                var nonce = Assert.Single(req.Headers.GetValues("X-Aspire-Nonce"));
                var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Signing), Encoding.UTF8.GetBytes($"{Account}\nstore-api"));
                var data = Encoding.UTF8.GetBytes($"store-api\n{timestamp}\n{nonce}");
                Assert.Equal(Convert.ToHexStringLower(HMACSHA256.HashData(key, data)),
                    Assert.Single(req.Headers.GetValues("X-Aspire-Signature")));
                return new(HttpStatusCode.NoContent);
            }
            return req.RequestUri!.AbsolutePath.EndsWith("/workers/domains", StringComparison.Ordinal)
                ? Result(new[] { new { service = "store-api", hostname = "api.example.org" } })
                : Result(new[] { new { name = "store-api-productscontainer", health = new { summary = "healthy", instances = new { active = 1 } } } });
        }));
        var source = new CloudflareResourceSource(http, Settings(Container, true), TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;
        var current = Assert.Single(await source.GetSnapshotAsync(ct));
        Assert.Equal("Running", current.State);
        Assert.Equal("Healthy", current.Health);
        Assert.Equal("restart", Assert.Single(current.Commands));
        Assert.True(await source.ExecuteAsync("products", "restart", ct));
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task Log_backlog_is_filtered_deduplicated_and_redacted()
    {
        static object Event(string worker, string id, string message) => new Dictionary<string, object>
        {
            ["$workers"] = new { scriptName = worker },
            ["$metadata"] = new { id, service = "store-api", message, level = "error" },
            ["timestamp"] = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds()
        };
        using var http = new HttpClient(new ReadHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.EndsWith("/workers/observability/telemetry/query", req.RequestUri!.AbsolutePath);
            return Result(new { events = new { events = new[]
            {
                Event("other-worker", "a", "other tenant"),
                Event("store-api", "b", "completed"),
                Event("store-api", "b", "completed"),
                Event("store-api", "c", $"debug: {Read}"),
                Event("store-api", "d", "Password=plaintext")
            } } });
        }));
        var source = new CloudflareResourceSource(http, Settings(Container), TimeProvider.System);
        var lines = new List<ConsoleLine>();
        await foreach (var line in source.WatchLogsAsync("products", true, TestContext.Current.CancellationToken))
            lines.Add(line);
        Assert.Equal(["completed", "[redacted]", "[redacted]"], lines.Select(line => line.Content));
        Assert.All(lines, line => Assert.True(line.IsError));
    }

    [Fact]
    public async Task Read_retries_transient_failures_and_honors_cancellation()
    {
        int count = 0;
        using var http = new HttpClient(new ReadHandler(_ =>
        {
            if (++count == 1)
                return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMilliseconds(5)) } };
            return Result(new { name = "ok" });
        }));
        var api = new CloudflareReadClient(http, Settings(Container), TimeProvider.System);
        var response = await api.ReadAsync("r2/buckets/ok", TestContext.Current.CancellationToken);
        Assert.Equal("ok", response.Text("name"));
        Assert.Equal(2, count);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            api.ReadAsync("r2/buckets/ok", new CancellationToken(canceled: true)));
        Assert.Equal(2, count);
    }
}
