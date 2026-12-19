using System.Net;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService;

internal static class Program
{
    public static Task Main(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        Hosting.DashboardProcess.Register(builder);
        builder.Services.AddCloudflareResourceSource(builder.Configuration);
        return CreateApp(builder).RunAsync();
    }

    internal static WebApplication CreateApp(WebApplicationBuilder builder, int port = 18891)
    {
        var options = ResourceServerOptions.Read(builder.Configuration);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<DashboardResourceMapper>();
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);

        // Only the Dashboard in the same container may reach this service. Ignore inherited
        // ASP.NET listener settings, including any endpoints intended for the Dashboard.
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Configure(new ConfigurationBuilder().Build());
            server.AddServerHeader = false;
            server.Listen(IPAddress.Loopback, port, endpoint => endpoint.Protocols = HttpProtocols.Http2);
        });
        builder.Services.AddGrpc(grpc =>
        {
            grpc.EnableDetailedErrors = false;
            grpc.MaxReceiveMessageSize = 64 * 1024;
            grpc.Interceptors.Add<ResourceServiceInterceptor>();
        });

        var app = builder.Build();
        app.MapGrpcService<CloudflareDashboardService>();
        return app;
    }
}
