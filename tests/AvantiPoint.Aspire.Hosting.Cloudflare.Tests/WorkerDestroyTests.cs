using System.Net;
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

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests;

public sealed class WorkerDestroyTests : HttpMessageHandler
{
    private HttpStatusCode _status;
    private int _checks;

    [Fact]
    public async Task Post_delete_failure_is_reconciled_only_for_a_confirmed_missing_script()
    {
        _status = HttpStatusCode.NotFound;
        await DestroyAsync();
        Assert.Equal(1, _checks);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Failure_is_preserved_when_script_exists_or_absence_is_uncertain(HttpStatusCode status)
    {
        _status = status;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DestroyAsync());
        Assert.Equal("Wrangler failed", error.Message);
        Assert.Equal(1, _checks);
    }

    [Theory]
    [InlineData(false, """{"name":"actual-script"}""")]
    [InlineData(true, "{}")]
    [InlineData(true, """{"name":"actual-script","site":{"bucket":"./public"}}""")]
    [InlineData(true, """{"name":"actual-script","containers":[]}""")]
    [InlineData(true, """{"name":"actual-script","account_id":"other"}""")]
    [InlineData(true, """{"name":"../foreign"}""")]
    public async Task No_fallback_for_unresolved_legacy_or_non_script_targets(bool enabled, string config)
    {
        _status = HttpStatusCode.NotFound;
        await Assert.ThrowsAsync<InvalidOperationException>(() => DestroyAsync(enabled, config));
        Assert.Equal(0, _checks);
    }

    private async Task DestroyAsync(bool enabled = true, string config = """{"name":"actual-script"}""")
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("worker-destroy-");
        try
        {
            await File.WriteAllTextAsync(Path.Join(directory.FullName, "wrangler.jsonc"), config, ct);
            var builder = DistributedApplication.CreateBuilder([]);
            var cf = builder.AddCloudflareEnvironment().WithDashboard(enabled);
            var resource = cf.AddCloudflareWorker("logical-name", directory.FullName).Resource;
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient("CloudflareDashboard").Returns(_ =>
                new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://fixture.invalid/") });
            using var services = new ServiceCollection().AddSingleton(factory).BuildServiceProvider();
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
                    Assert.Equal(["delete", "--force"], call.ArgAt<IReadOnlyList<string>>(0));
                    return Task.FromException<CliResult>(new InvalidOperationException("Wrangler failed"));
                });
            await new WorkerPublishTarget(NullLogger<WorkerPublishTarget>.Instance, cli).DestroyAsync(context, resource, ct);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _checks++;
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/accounts/account/workers/scripts/actual-script/settings", request.RequestUri!.PathAndQuery);
        Assert.Equal("Bearer fixture", request.Headers.Authorization?.ToString());
        return Task.FromResult(new HttpResponseMessage(_status));
    }
}
