namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

public static class LiveServiceExtensions
{
    public static IServiceCollection AddCloudflareResourceSource(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new LiveSettings(configuration));
        services.AddSingleton(TimeProvider.System);
        // No default HttpClientFactory logging of sensitive resource paths or signed requests.
        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        });
        services.AddSingleton<IResourceSource, CloudflareResourceSource>();
        return services;
    }
}
