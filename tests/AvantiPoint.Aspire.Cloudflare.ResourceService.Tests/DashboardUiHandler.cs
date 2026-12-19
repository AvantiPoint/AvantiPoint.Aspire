using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests;

// Only provider HTTP boundaries are replaced. The live resource provider, polling,
// gRPC server, Blazor circuit and Dashboard command executor run unmodified.
internal sealed class DashboardUiHandler : HttpMessageHandler
{
    public const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public string ReadKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string CommandKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public TaskCompletionSource Restarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _events;
    private int _restarts;
    public int RestartCount => Volatile.Read(ref _restarts);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.AbsoluteUri == "https://orders.sample.eastus2.azurecontainerapps.io/health")
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Empty(request.Headers);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
        if (uri.AbsoluteUri == "https://store-api.probe.workers.dev/_aspire/restart")
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Null(request.Headers.Authorization);
            var timestamp = Assert.Single(request.Headers.GetValues("X-Aspire-Timestamp"));
            var nonce = Assert.Single(request.Headers.GetValues("X-Aspire-Nonce"));
            var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(CommandKey), Encoding.UTF8.GetBytes($"{Account}\nstore-api"));
            var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"store-api\n{timestamp}\n{nonce}"));
            Assert.True(CryptographicOperations.FixedTimeEquals(signature,
                Convert.FromHexString(Assert.Single(request.Headers.GetValues("X-Aspire-Signature")))));
            Interlocked.Increment(ref _restarts);
            Restarted.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }

        Assert.Equal("api.cloudflare.com", uri.Host);
        Assert.True(request.Headers.Authorization?.Parameter == ReadKey);
        var prefix = $"/client/v4/accounts/{Account}/";
        Assert.StartsWith(prefix, uri.AbsolutePath);
        object result = uri.PathAndQuery[prefix.Length..] switch
        {
            "containers/applications?name=store-api-container" =>
                new[] { new { name = "store-api-container", health = new { summary = "healthy", instances = new { active = 1 } } } },
            "workers/scripts/store-api/subdomain" => new { enabled = true },
            "workers/subdomain" => new { subdomain = "probe" },
            "workers/observability/telemetry/query" when request.Method == HttpMethod.Post => Event(),
            _ => throw new InvalidOperationException("Unexpected Cloudflare operation.")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { success = true, result })
        });
    }

    private object Event()
    {
        var number = Interlocked.Increment(ref _events);
        var entry = new Dictionary<string, object>
        {
            ["$metadata"] = new { service = "store-api", id = $"event-{number}", message = number == 1 ? ReadKey : $"catalog-console-{number}" },
            ["$workers"] = new { scriptName = "store-api" },
            ["timestamp"] = DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds()
        };
        return new { events = new { events = new[] { entry } } };
    }
}
