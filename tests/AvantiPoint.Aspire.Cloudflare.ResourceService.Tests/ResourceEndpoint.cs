using Aspire.DashboardService.Proto.V1;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests;

internal sealed class ResourceEndpoint : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly GrpcChannel _channel;

    public const string Key = "resource-service-test-key-32-characters";
    public const string Header = "x-resource-service-api-key";
    public static Metadata Credentials => new() { { Header, Key } };
    public DashboardService.DashboardServiceClient Client { get; }
    public TestResourceSource Source { get; }

    private ResourceEndpoint(WebApplication app, TestResourceSource source)
    {
        _app = app;
        Source = source;
        _channel = GrpcChannel.ForAddress(app.Urls.Single());
        Client = new DashboardService.DashboardServiceClient(_channel);
    }

    public static async Task<ResourceEndpoint> StartAsync(bool allowRestart = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration["CF_DASHBOARD_APPLICATION"] = "probe";
        builder.Configuration["CF_DASHBOARD_ENVIRONMENT"] = "staging";
        builder.Configuration["CF_DASHBOARD_READ_TOKEN"] = "reader-token";
        builder.Configuration["CF_DASHBOARD_COMMAND_TOKEN"] = "restart-token-for-test-use-only-32-chars";
        builder.Configuration["CF_DASHBOARD_ALLOW_RESTART"] = allowRestart.ToString();
        builder.Configuration["CF_DASHBOARD_POLL_SECONDS"] = "5";
        builder.Configuration["Dashboard:ResourceServiceClient:ApiKey"] = Key;
        var source = new TestResourceSource();
        builder.Services.AddSingleton<IResourceSource>(source);
        var app = Program.CreateApp(builder, port: 0);
        await app.StartAsync(Xunit.TestContext.Current.CancellationToken);
        return new ResourceEndpoint(app, source);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
