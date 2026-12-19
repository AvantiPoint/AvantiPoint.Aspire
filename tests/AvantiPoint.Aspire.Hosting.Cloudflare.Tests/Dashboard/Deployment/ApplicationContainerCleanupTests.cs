using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Deployment;

public sealed class ApplicationContainerCleanupTests : HttpMessageHandler
{
    private const string Worker = "fixture-api";
    private const string Repository = "fixture-api-apicontainer";
    private const string Script = "/accounts/account/workers/scripts/fixture-api";
    private const string Applications = "/accounts/account/containers/applications";
    private const string Id = "a475ad89-3095-4a48-9794-748772196bd7";
    private static readonly string Marker = "ASPIRE_CF_OWNER_" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"account\n{Worker}\nfixture\nqa")))[..32];

    private readonly List<string> _operations = [];
    private bool _workerExists = true;
    private bool _appExists = true;
    private bool _registryFailure;
    private string _problem = string.Empty;

    [Fact]
    public async Task Destroy_removes_only_the_owned_container_and_worker_version_tags_before_worker()
    {
        await DestroyAsync();
        await DestroyAsync();
        Assert.Equal([
            $"{Applications}/{Id}",
            "containers images list --json",
            $"containers images delete {Repository}:1234abcd --skip-confirmation",
            Script
        ], _operations);
    }

    [Theory]
    [InlineData("missing-marker")]
    [InlineData("foreign-marker")]
    [InlineData("conflicting-marker")]
    [InlineData("plain-marker")]
    [InlineData("foreign-script")]
    [InlineData("foreign-class")]
    [InlineData("foreign-binding")]
    [InlineData("foreign-namespace")]
    public async Task Missing_or_conflicting_ownership_never_falls_back_to_delete_by_name(string problem)
    {
        _problem = problem;
        await Assert.ThrowsAsync<InvalidOperationException>(() => DestroyAsync());
        Assert.Empty(_operations);
    }

    [Fact]
    public async Task Partial_deploy_without_an_application_can_still_recover_after_registry_failure()
    {
        _appExists = false;
        _registryFailure = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DestroyAsync());
        Assert.DoesNotContain("private-fixture", error.ToString());
        Assert.True(_workerExists);
        _registryFailure = false;
        await DestroyAsync();
        Assert.Equal(["containers images list --json", "containers images list --json",
            $"containers images delete {Repository}:1234abcd --skip-confirmation", Script], _operations);
    }

    [Fact]
    public async Task Ownership_lost_during_cleanup_prevents_worker_delete()
    {
        _problem = "changed-owner";
        await Assert.ThrowsAsync<InvalidOperationException>(() => DestroyAsync());
        Assert.True(_workerExists);
        Assert.DoesNotContain(Script, _operations);
    }

    [Fact]
    public async Task Explicit_opt_out_preserves_the_existing_Wrangler_path()
    {
        await DestroyAsync(enroll: false);
        Assert.Equal(["delete --name fixture-api"], _operations);
    }

    private async Task DestroyAsync(bool enroll = true)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = DistributedApplication.CreateBuilder([]);
        var cf = builder.AddCloudflareEnvironment().WithDashboard(o =>
        {
            o.ApplicationName = "fixture";
            o.EnvironmentName = "qa";
            o.AutomaticTelemetry = enroll;
        });
        var resource = builder.AddResource(new ProjectResource("api"))
            .PublishAsCloudflareContainer(cf, o => o.WorkerName = Worker).Resource;
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("CloudflareDashboard").Returns(_ =>
            new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://fixture.invalid/") });
        using var services = new ServiceCollection().AddSingleton(factory)
            .AddSingleton(Substitute.For<Microsoft.Extensions.Hosting.IHostEnvironment>()).BuildServiceProvider();
        var context = new CloudflareDeployContext
        {
            AccountId = "account",
            ApiToken = "fixture",
            Environment = cf.Resource,
            Step = new PipelineStepContext
            {
                ReportingStep = null!,
                PipelineContext = new PipelineContext(new DistributedApplicationModel(builder.Resources), builder.ExecutionContext,
                    services, NullLogger.Instance, ct)
            }
        };
        var cli = Substitute.For<IWranglerCli>();
        cli.RunAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<ILogger?>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                _operations.Add(string.Join(' ', call.ArgAt<IReadOnlyList<string>>(0)));
                if (_registryFailure) throw new InvalidOperationException("private-fixture");
                return Task.FromResult(new CliResult
                {
                    ExitCode = 0, StandardError = "",
                    StandardOutput = """
                        [{"name":"fixture-api-apicontainer","tags":["1234abcd","87654321"]},{"name":"fixture-api","tags":["1234abcd"]}]
                        """,
                });
            });
        await new ContainerPublishTarget(NullLogger<ContainerPublishTarget>.Instance, cli).DestroyAsync(context, resource, ct);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Delete)
        {
            _operations.Add(request.RequestUri.PathAndQuery);
            if (path == $"{Applications}/{Id}") _appExists = false;
            if (path == Script) _workerExists = false;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
        if (path == Script + "/settings" && !_workerExists)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        object result = path switch
        {
            Script + "/settings" => new
            {
                bindings = new object[]
                {
                    new
                    {
                        type = _problem == "plain-marker" ? "plain_text" : "secret_text",
                        name = _problem switch
                        {
                            "missing-marker" => "USER_SECRET",
                            "foreign-marker" => "ASPIRE_CF_OWNER_DIFFERENT",
                            "changed-owner" when !_appExists => "ASPIRE_CF_OWNER_CHANGED",
                            _ => Marker,
                        }
                    },
                    new { type = "secret_text", name = _problem == "conflicting-marker" ? "ASPIRE_CF_OWNER_OTHER" : "ASPIRE_CF_OTLP_TOKEN" },
                    new
                    {
                        type = "durable_object_namespace",
                        name = _problem == "foreign-binding" ? "OTHER" : "API_CONTAINER",
                        class_name = _problem == "foreign-class" ? "Other" : "ApiContainer",
                        script_name = _problem == "foreign-script" ? "other" : null
                    },
                }
            },
            "/accounts/account/workers/durable_objects/namespaces" =>
                new[] { new { id = "ours", script = Worker, @class = "ApiContainer" } },
            Applications when _appExists && request.RequestUri.Query == $"?name={Repository}" =>
                new[] { new { name = Repository, id = Id, durable_objects = new { namespace_id = _problem == "foreign-namespace" ? "other" : "ours" } } },
            Applications => Array.Empty<object>(),
            Script + "/versions" => new { items = new[] { new { id = "1234abcd-aebc-4c42-8136-f219dc4878b2" } } },
            _ => throw new InvalidOperationException(path)
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { result }) });
    }
}
