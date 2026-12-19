using Aspire.DashboardService.Proto.V1;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Xunit;
using static AvantiPoint.Aspire.Cloudflare.ResourceService.Tests.ResourceEndpoint;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests;

public class ResourceProtocolTests
{
    [Fact]
    public async Task Dashboard_api_key_is_required_once_on_unary_and_streaming_calls()
    {
        await using var endpoint = await StartAsync();
        foreach (var headers in new[] { new Metadata(), new Metadata { { Header, "other-environment" } },
            new Metadata { { Header, Key }, { Header, Key } } })
        {
            var error = await Assert.ThrowsAsync<RpcException>(() => endpoint.Client
                .GetApplicationInformationAsync(new(), headers, cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);
            Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
        }

        using var call = endpoint.Client.WatchResources(new(), cancellationToken: TestContext.Current.CancellationToken);
        var denied = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.Unauthenticated, denied.StatusCode);
        var info = await endpoint.Client.GetApplicationInformationAsync(new(), Credentials, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("probe (staging)", info.ApplicationName);
    }

    [Fact(Timeout = 30_000)]
    public async Task Subscription_delivers_scoped_initial_snapshot_deltas_and_reconnect_snapshot()
    {
        await using var endpoint = await StartAsync();
        var api = new ResourceSnapshot("api", "Container")
        {
            State = "Running", Health = "Healthy", Parent = "cloudflare", Dependencies = ["bucket"],
            Environment = new Dictionary<string, string> { ["PRIVATE"] = "never transmit me" },
            Endpoints = new Dictionary<string, string>
            {
                ["public"] = "https://api.example.org/?secret=unsafe",
                ["internal"] = "http://internal:8080",
                ["sensitive"] = "https://user:unsafe@example.org",
            },
            InternalEndpoints = new HashSet<string> { "internal" },
            Properties = new Dictionary<string, string>
            {
                ["ConnectionStrings__uploads"] = "unsafe",
                ["status"] = "reader-token",
                ["Api-Key"] = "unsafe",
            },
        };
        endpoint.Source.Resources = [new("cloudflare", "Cloudflare"), api, new("bucket", "R2")];
        using var call = endpoint.Client.WatchResources(new(), Credentials, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        var snapshot = call.ResponseStream.Current.InitialData;
        // Dashboard Resource.ToViewModel rejects the entire batch when either
        // CreatedAt or any Url.DisplayProperties is absent from the wire.
        Assert.All(snapshot.Resources, item =>
        {
            Assert.NotNull(item.CreatedAt);
            Assert.Null(item.StartedAt);
            Assert.All(item.Urls, url => Assert.Equal(url.EndpointName, url.DisplayProperties.DisplayName));
        });
        var resource = Assert.Single(snapshot.Resources, r => r.Name == "api");
        Assert.Equal("probe/staging/api", resource.Uid);
        Assert.Equal(HealthStatus.Healthy, Assert.Single(resource.HealthReports).Status);
        Assert.Contains(resource.Relationships, r => r.ResourceName == "bucket" && r.Type == "Reference");
        Assert.Contains(resource.Relationships, r => r.ResourceName == "cloudflare" && r.Type == "Parent");
        Assert.Equal(2, resource.Urls.Count);
        Assert.Contains(resource.Urls, url => url.EndpointName == "internal" && url.IsInternal);
        Assert.False(Assert.Single(resource.Environment).HasValue);
        Assert.DoesNotContain("unsafe", resource.ToString());
        Assert.DoesNotContain("reader-token", resource.ToString());
        Assert.DoesNotContain("never transmit me", resource.ToString());

        endpoint.Source.Resources = [new("cloudflare", "Cloudflare"), api with { State = null, Health = null, Dependencies = [] }];
        Assert.True(await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        var changes = call.ResponseStream.Current.Changes.Value;
        Assert.Equal(2, changes.Count);
        Assert.Contains(changes, change => change.Delete?.ResourceName == "bucket");
        Assert.Contains(changes, change => change.Upsert is { Name: "api", HasState: false, HealthReports.Count: 0 });

        using var reconnect = endpoint.Client.WatchResources(new() { IsReconnect = true }, Credentials, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await reconnect.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        Assert.Equal(2, reconnect.ResponseStream.Current.InitialData.Resources.Count);
        Assert.Equal(resource.CreatedAt, Assert.Single(reconnect.ResponseStream.Current.InitialData.Resources, r => r.Name == "api").CreatedAt);
    }

    [Fact]
    public async Task Worker_telemetry_uses_script_identity_without_retargeting_relationships_or_logs()
    {
        await using var endpoint = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        endpoint.Source.Resources =
        [
            new("router", "Worker") { Properties = new Dictionary<string, string> { ["service.name"] = "store-router" } },
            new("api", "Container") { Parent = "router", Dependencies = ["router"] },
        ];
        using var call = endpoint.Client.WatchResources(new(), Credentials, cancellationToken: ct);
        Assert.True(await call.ResponseStream.MoveNext(ct));
        var resources = call.ResponseStream.Current.InitialData.Resources;
        var worker = Assert.Single(resources, resource => resource.Name == "store-router");
        Assert.Equal("router", worker.DisplayName);
        var api = Assert.Single(resources, resource => resource.Name == "api");
        Assert.Equal("store-router", Assert.Single(api.Properties, p => p.Name == "resource.parentName").Value.StringValue);
        Assert.Contains(api.Relationships, r => r.Type == "Reference" && r.ResourceName == "router");

        using var logs = endpoint.Client.WatchResourceConsoleLogs(new() { ResourceName = worker.Name, SuppressFollow = true },
            Credentials, cancellationToken: ct);
        Assert.True(await logs.ResponseStream.MoveNext(ct));
        Assert.Equal("router", endpoint.Source.LogResource);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Console_logs_support_backlog_and_follow_cancellation(bool suppressFollow)
    {
        await using var endpoint = await StartAsync();
        endpoint.Source.Resources = [new("api", "Container")];
        using var logs = endpoint.Client.WatchResourceConsoleLogs(new() { ResourceName = "api", SuppressFollow = suppressFollow },
            Credentials, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await logs.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        var first = Assert.Single(logs.ResponseStream.Current.LogLines);
        Assert.Contains("First message", first.Text);
        Assert.Equal(72, first.LineNumber);
        Assert.True(await logs.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        var second = Assert.Single(logs.ResponseStream.Current.LogLines);
        Assert.Equal(73, second.LineNumber);
        Assert.True(second.IsStdErr);
        Assert.DoesNotContain(Key, second.Text);
        if (suppressFollow)
            Assert.False(await logs.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        else
            logs.Dispose();
        await endpoint.Source.LogClosed.Task.WaitAsync(TestContext.Current.CancellationToken);

        using var other = endpoint.Client.WatchResourceConsoleLogs(new() { ResourceName = "other-app" },
            Credentials, cancellationToken: TestContext.Current.CancellationToken);
        var denied = await Assert.ThrowsAsync<RpcException>(() => other.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.NotFound, denied.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_is_opt_in_and_limited_to_the_current_snapshot(bool allowRestart)
    {
        await using var endpoint = await StartAsync(allowRestart);
        endpoint.Source.Resources = [new("api", "Container") { Commands = ["restart", "delete"] }];
        using var call = endpoint.Client.WatchResources(new(), Credentials, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        var commands = Assert.Single(call.ResponseStream.Current.InitialData.Resources).Commands;
        var request = new ResourceCommandRequest { ResourceName = "api", ResourceType = "Container", CommandName = "restart" };
        if (allowRestart)
        {
            Assert.Equal("restart", Assert.Single(commands).Name);
            var outcome = await endpoint.Client.ExecuteResourceCommandAsync(request, Credentials, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ResourceCommandResponseKind.Succeeded, outcome.Kind);
        }
        else
        {
            Assert.Empty(commands);
            await AssertDeniedAsync(request);
        }
        request.CommandName = "delete";
        await AssertDeniedAsync(request);
        request.CommandName = "restart";
        request.ResourceName = "other-app";
        await AssertDeniedAsync(request);
        request.ResourceName = "api";
        request.ResourceType = "Worker";
        await AssertDeniedAsync(request);
        request.ResourceType = "Container";
        endpoint.Source.Resources = [];
        await AssertDeniedAsync(request);
        Assert.Equal(allowRestart ? 1 : 0, endpoint.Source.Executions);

        async Task AssertDeniedAsync(ResourceCommandRequest invalid)
        {
            var error = await Assert.ThrowsAsync<RpcException>(() =>
                endpoint.Client.ExecuteResourceCommandAsync(invalid, Credentials, cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);
            Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
        }
    }

    [Fact]
    public async Task Provider_errors_are_retryable_without_leaking_diagnostics()
    {
        await using var endpoint = await StartAsync();
        endpoint.Source.Error = "request included " + Key;
        using var call = endpoint.Client.WatchResources(new(), Credentials, cancellationToken: TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.Unavailable, error.StatusCode);
        Assert.DoesNotContain(Key, error.Status.Detail);
    }

    [Fact]
    public void Service_rejects_missing_or_shared_credential_configuration()
    {
        var config = new ConfigurationManager
        {
            ["CF_DASHBOARD_APPLICATION"] = "app",
            ["CF_DASHBOARD_ENVIRONMENT"] = "test",
        };
        Assert.Throws<InvalidOperationException>(() => ResourceServerOptions.Read(config));
        config["Dashboard:ResourceServiceClient:ApiKey"] = Key;
        config["CF_DASHBOARD_ALLOW_RESTART"] = "true";
        Assert.Throws<InvalidOperationException>(() => ResourceServerOptions.Read(config));
        config["CF_DASHBOARD_READ_TOKEN"] = "reader";
        config["CF_DASHBOARD_COMMAND_TOKEN"] = "reader";
        Assert.Throws<InvalidOperationException>(() => ResourceServerOptions.Read(config));
    }

    [Fact(Timeout = 20_000)]
    public async Task Optional_channels_remain_connected_without_exposing_a_terminal()
    {
        await using var endpoint = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        using var terminals = endpoint.Client.WatchTerminals(new(), Credentials, cancellationToken: ct);
        Assert.True(await terminals.ResponseStream.MoveNext(ct));
        Assert.Empty(terminals.ResponseStream.Current.Snapshot.Terminals);
        using var interactions = endpoint.Client.WatchInteractions(Credentials, cancellationToken: ct);
        await interactions.ResponseHeadersAsync.WaitAsync(ct);
        await interactions.RequestStream.CompleteAsync();
        Assert.False(await interactions.ResponseStream.MoveNext(ct));
        using var attachment = endpoint.Client.AttachTerminal(Credentials, cancellationToken: ct);
        var denied = await Assert.ThrowsAsync<RpcException>(() => attachment.ResponseStream.MoveNext(ct));
        Assert.Equal(StatusCode.Unimplemented, denied.StatusCode);
    }
}
