using Aspire.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Deployment;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Deployment;

public sealed class DashboardWorkerDeployerTests : HttpMessageHandler
{
    private const string Name = "test-dashboard";
    private const string ContainerId = "aa5e9321-aebc-4c42-8136-f219dc4878b2";
    private readonly List<string> _deletes = [];
    private readonly List<string> _commands = [];
    private string? _owner = Name;
    private string? _namespace = "ours";
    private bool _otherApplication;
    private string _rolloutStatus = "completed";
    private bool _failRegistry;
    private string _host = "test-dashboard.fixture.workers.dev";
    private int _subdomainReads;
    private Func<int, object?>? _subdomainResponse;
    private bool _domainAttached = true;
    private const string DomainId = "dbe10b4bc17c295377eabd600e1787fd";
    private JsonElement _domainRequest;

    [Fact]
    public async Task Domain_Preflight_Rejects_Unrelated_Workers_Before_Provisioning()
    {
        using var http = CreateClient();
        var deployer = CreateDeployer(http);
        var ct = TestContext.Current.CancellationToken;
        await deployer.CheckDomainAsync(Name, "dashboard.example.com", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => deployer.CheckDomainAsync(Name, "other.example.com", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => deployer.CheckDomainAsync(Name, "*.example.com", ct));
        Assert.Empty(_commands);
        Assert.Empty(_deletes);
    }

    [Fact]
    public async Task Custom_Domain_Does_Not_Override_Dns_And_Is_Detached_Before_Destroy()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var http = CreateClient();
            var deployer = CreateDeployer(http);
            var ct = TestContext.Current.CancellationToken;
            _host = "dashboard.example.com";
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "wrangler.jsonc"), JsonSerializer.Serialize(new
            {
                name = Name,
                workers_dev = false,
                preview_urls = false,
                vars = new { CF_DASHBOARD_OWNER = Name, DASHBOARD_HOST = _host },
                containers = new[] { new { name = Name, class_name = "DashboardContainer" } },
            }), ct);
            var secrets = new Dictionary<string, string> { ["RESOURCE_COMMAND_TOKEN"] = "test", ["OTLP_KEY"] = "fixture" };
            await deployer.DeployAsync(Name, dir.FullName, secrets, true, ct);
            Assert.False(_domainRequest.GetProperty("override_existing_dns_record").GetBoolean());
            Assert.False(_domainRequest.GetProperty("override_existing_origin").GetBoolean());
            Assert.False(_domainRequest.GetProperty("override_scope").GetBoolean());
            var origin = Assert.Single(_domainRequest.GetProperty("origins").EnumerateArray());
            Assert.Equal(_host, origin.GetProperty("hostname").GetString());
            Assert.False(origin.GetProperty("previews_enabled").GetBoolean());
            await deployer.DeleteAsync(Name, true, ct);
            Assert.Equal($"/accounts/account/workers/domains/{DomainId}", _deletes[^2]);
            Assert.False(_domainAttached);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Domain_Change_Refuses_To_Alter_Existing_Worker()
    {
        using var http = CreateClient();
        _host = "dashboard.example.com";
        var env = DistributedApplication.CreateBuilder([]).AddCloudflareEnvironment().Resource;
        var deployer = CreateDeployer(http, env);
        await Assert.ThrowsAsync<InvalidOperationException>(() => deployer.CheckOwnershipAsync(Name, TestContext.Current.CancellationToken));
        Assert.Empty(_commands);
        Assert.Empty(_deletes);
    }

    [Theory]
    [InlineData("different-app", "ours")]
    [InlineData("test-dashboard", "unrelated-namespace")]
    public async Task Destroy_Requires_Worker_Marker_And_Matching_Namespace(string owner, string namespaceId)
    {
        _owner = owner;
        _namespace = namespaceId;
        using var http = CreateClient();
        var deployer = CreateDeployer(http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => deployer.DeleteAsync(Name, true, TestContext.Current.CancellationToken));
        Assert.Empty(_commands);
        Assert.Empty(_deletes);
    }

    [Fact]
    public async Task Destroy_Cleans_Only_Proven_Image_Tags_Then_Worker_And_Can_Be_Repeated()
    {
        using var http = CreateClient();
        var deployer = CreateDeployer(http);
        var ct = TestContext.Current.CancellationToken;
        await deployer.DeleteAsync(Name, true, ct);
        await deployer.DeleteAsync(Name, true, ct);
        Assert.Equal([$"/accounts/account/containers/applications/{ContainerId}", $"/accounts/account/workers/scripts/{Name}"], _deletes);
        Assert.Equal(["containers images list --json", $"containers images delete {Name}:ae123456 --skip-confirmation"], _commands);
    }

    [Fact]
    public async Task Destroy_Does_Not_Remove_Images_Used_By_Another_Application()
    {
        _otherApplication = true;
        using var http = CreateClient();
        await CreateDeployer(http).DeleteAsync(Name, true, TestContext.Current.CancellationToken);
        Assert.Equal(["containers images list --json"], _commands);
    }

    [Fact]
    public async Task Interrupted_Registry_Cleanup_Retains_Owner_For_Retry_And_Hides_Cli_Output()
    {
        _failRegistry = true;
        using var http = CreateClient();
        var deployer = CreateDeployer(http);
        var ct = TestContext.Current.CancellationToken;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => deployer.DeleteAsync(Name, true, ct));
        Assert.DoesNotContain("private-fixture", error.ToString());
        Assert.Equal(Name, _owner);
        Assert.Single(_deletes);
        _failRegistry = false;
        await deployer.DeleteAsync(Name, true, ct);
        Assert.Null(_owner);
        Assert.Equal(2, _deletes.Count);
    }

    [Fact]
    public async Task Redeploy_Removes_Retired_Secrets_Only_And_Refuses_Previews()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var http = CreateClient();
            var deployer = CreateDeployer(http);
            var ct = TestContext.Current.CancellationToken;
            var secrets = new Dictionary<string, string> { ["OTLP_KEY"] = "private-fixture" };
            async Task Deploy(bool previews)
            {
                await File.WriteAllTextAsync(Path.Combine(dir.FullName, "wrangler.jsonc"), JsonSerializer.Serialize(new
                {
                    name = Name,
                    preview_urls = previews,
                    workers_dev = true,
                    vars = new { CF_DASHBOARD_OWNER = Name, DASHBOARD_HOST = _host },
                    containers = new[] { new { name = Name, class_name = "DashboardContainer" } },
                }), ct);
                await deployer.DeployAsync(Name, dir.FullName, secrets, true, ct);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => Deploy(true));
            Assert.Empty(_commands);
            await Deploy(false);
            Assert.Equal([$"/accounts/account/workers/scripts/{Name}/secrets/RESOURCE_COMMAND_TOKEN"], _deletes);
            Assert.DoesNotContain("private-fixture", Assert.Single(_commands));
            _subdomainResponse = _ => new { enabled = true, previews_enabled = true };
            var unsafeDomain = await Assert.ThrowsAsync<InvalidOperationException>(() => Deploy(false));
            Assert.Contains("preview", unsafeDomain.Message, StringComparison.OrdinalIgnoreCase);
            _subdomainResponse = null;
            _rolloutStatus = "reverted";
            var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => Deploy(false));
            Assert.Contains("rollout", failed.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Subdomain_Propagation_Rechecks_Both_Flags_Without_Redeploying()
    {
        _subdomainResponse = read => read switch
        {
            1 => null, // Worker visible, subdomain still returning 404
            2 => new { enabled = false, previews_enabled = false },
            3 => new { enabled = true, previews_enabled = true },
            _ => new { enabled = true, previews_enabled = false },
        };
        await DeployIngestionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, _subdomainReads);
        Assert.Single(_commands);
        Assert.Empty(_deletes);
    }

    [Theory]
    [InlineData("""{"enabled":true,"previews_enabled":false}""")]
    [InlineData("""{"enabled":false,"previews_enabled":true}""")]
    [InlineData("""{"enabled":false}""")]
    [InlineData("""{"previews_enabled":false}""")]
    [InlineData("""{"enabled":false,"previews_enabled":"false"}""")]
    public async Task Unverified_Subdomain_Never_Attaches_Custom_Domain(string settings)
    {
        _host = "dashboard.example.com";
        var response = JsonSerializer.Deserialize<JsonElement>(settings);
        _subdomainResponse = _ => response;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DeployIngestionAsync(TestContext.Current.CancellationToken));
        Assert.Contains("preview", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(16, _subdomainReads);
        Assert.Equal(JsonValueKind.Undefined, _domainRequest.ValueKind);
        Assert.Single(_commands);
        Assert.Empty(_deletes);
    }

    [Fact]
    public async Task Cancellation_Stops_Subdomain_Rechecks()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _subdomainResponse = _ =>
        {
            cancellation.Cancel();
            return new { enabled = true, previews_enabled = true };
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DeployIngestionAsync(cancellation.Token));
        Assert.Equal(1, _subdomainReads);
        Assert.Single(_commands);
    }

    private async Task DeployIngestionAsync(CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var http = CreateClient();
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "wrangler.jsonc"), JsonSerializer.Serialize(new
            {
                name = Name,
                workers_dev = _host.EndsWith(".workers.dev", StringComparison.Ordinal),
                preview_urls = false,
                vars = new { CF_DASHBOARD_OWNER = Name, OTLP_HOST = _host },
            }), ct);
            await CreateDeployer(http).DeployAsync(Name, dir.FullName, new Dictionary<string, string>(), false, ct);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private HttpClient CreateClient() => new(this, disposeHandler: false) { BaseAddress = new Uri("https://fixture.invalid/") };

    private DashboardWorkerDeployer CreateDeployer(HttpClient http, CloudflareEnvironmentResource? environment = null)
    {
        var cli = Substitute.For<IWranglerCli>();
        cli.RunAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<ILogger?>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                _commands.Add(string.Join(' ', call.ArgAt<IReadOnlyList<string>>(0)));
                if (_failRegistry) throw new InvalidOperationException("private-fixture");
                return Task.FromResult(new CliResult
                {
                    ExitCode = 0, StandardError = "",
                    StandardOutput = """
                        [{"name":"test-dashboard","tags":["ae123456","latest","1234abcd"]},{"name":"other","tags":["ae123456"]}]
                        """,
                });
            });
        return new(new DashboardApiClient(http, "fixture"), cli,
            new CloudflareDeployContext { ApiToken = "fixture", AccountId = "account", Step = null!, Environment = environment! },
            NullLogger.Instance, subdomainRetryDelay: TimeSpan.Zero);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Put && path.EndsWith("/domains/records", StringComparison.Ordinal))
        {
            _domainRequest = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            _domainAttached = true;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Delete)
        {
            _deletes.Add(path);
            if (path.EndsWith(DomainId, StringComparison.Ordinal)) _domainAttached = false;
            if (path.EndsWith(ContainerId, StringComparison.Ordinal)) _namespace = null;
            if (path.EndsWith("/" + Name, StringComparison.Ordinal)) _owner = null;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (_owner == null && path.EndsWith("/settings", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (path.EndsWith("/subdomain", StringComparison.Ordinal) && _subdomainResponse is not null)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var settings = _subdomainResponse(++_subdomainReads);
            return settings is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, result = settings }) };
        }
        object result = path switch
        {
            "/accounts/account/workers/scripts/test-dashboard/subdomain" => new
            {
                enabled = _host.EndsWith(".workers.dev", StringComparison.Ordinal), previews_enabled = false,
            },
            "/accounts/account/workers/domains" when !_domainAttached => Array.Empty<object>(),
            "/accounts/account/workers/domains" => new object[]
            {
                new { hostname = "dashboard.example.com", service = Name, id = DomainId, previews_enabled = false, enabled = true },
                new { hostname = "other.example.com", service = "another-worker" },
            },
            "/accounts/account/workers/scripts/test-dashboard/settings" => new
            {
                bindings = new object[]
                {
                    new { type = "plain_text", name = "CF_DASHBOARD_OWNER", text = _owner },
                    new { type = "plain_text", name = "DASHBOARD_HOST", text = _host },
                    new { type = "durable_object_namespace", name = "DASHBOARD", class_name = "DashboardContainer", namespace_id = "ours" },
                    new { type = "secret_text", name = "RESOURCE_COMMAND_TOKEN" },
                    new { type = "secret_text", name = "OTLP_KEY" },
                    new { type = "secret_text", name = "USER_SECRET" },
                },
            },
            "/accounts/account/workers/scripts/test-dashboard/versions" => new { items = new[] { new { id = "ae123456-5dc3-4370-a31d-c03edfab4673" } } },
            "/accounts/account/containers/applications" when _namespace != null =>
                new[] { new { id = ContainerId, name = Name, durable_objects = new { namespace_id = _namespace }, active_rollout_id = ContainerId } },
            $"/accounts/account/containers/applications/{ContainerId}/rollouts/{ContainerId}" => new { status = _rolloutStatus },
            "/accounts/account/containers/applications" when _otherApplication =>
                new[] { new { name = "other", configuration = new { image = $"registry.cloudflare.com/account/{Name}:ae123456" } } },
            "/accounts/account/containers/applications" => Array.Empty<object>(),
            _ => throw new InvalidOperationException(path),
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, result }) };
    }
}
