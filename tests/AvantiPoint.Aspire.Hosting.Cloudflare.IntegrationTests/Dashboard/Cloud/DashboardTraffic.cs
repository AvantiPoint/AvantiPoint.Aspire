using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

/// <summary>Only used by the explicitly gated, single-account deployment test.</summary>
internal sealed class DashboardTraffic(DashboardAppHost app, string subdomain)
{
    public string Worker => app.Name + "-api";
    public string Container => Worker + "-apicontainer";
    public string Sink => app.Name + "-sink";
    public string Authorization { get; } = "Bearer " + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private string Digest => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Authorization)));
    private string ApiOrigin => $"https://{Worker}.{subdomain}.workers.dev";

    public async Task ProvisionAsync(string account, string token, CancellationToken ct)
    {
        // This pre-existing service must outlive the Dashboard binding. Its only
        // retained data is a set of five receipt flags. No payloads or secrets.
        var directory = Directory.CreateDirectory(Path.Combine(app.DirectoryPath, "sink")).FullName;
        var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../Dashboard/Cloud/observer.mjs"));
        File.Copy(source, Path.Combine(directory, "observer.mjs"));
        await File.WriteAllTextAsync(Path.Combine(directory, "wrangler.jsonc"), JsonSerializer.Serialize(new
        {
            name = Sink, main = "observer.mjs", compatibility_date = "2026-10-01",
            workers_dev = true, preview_urls = false, observability = new { enabled = false },
            vars = new { AUTH_SHA256 = Digest, WORKER = app.Name },
            durable_objects = new { bindings = new[] { new { name = "RECEIPTS", class_name = "Receipts" } } },
            migrations = new[] { new { tag = "v1", new_sqlite_classes = new[] { "Receipts" } } }
        }), ct);
        await app.DeployObserverAsync(account, token, ct);
    }

    public async Task RemoveAsync(DashboardApiClient api, CancellationToken ct)
    {
        var path = $"workers/scripts/{Sink}";
        var settings = await api.SendAsync(HttpMethod.Get, path + "/settings", null, ct, allowNotFound: true);
        if (settings.ValueKind == JsonValueKind.Undefined) return;
        if (!settings.GetProperty("bindings").EnumerateArray().Any(b =>
            b.GetProperty("name").GetString() == "AUTH_SHA256" && b.GetProperty("type").GetString() == "plain_text" &&
            b.GetProperty("text").GetString() == Digest))
            throw new InvalidOperationException("Refusing to delete an unrecognized test collector.");
        await api.SendAsync(HttpMethod.Delete, path, null, ct, allowNotFound: true);
    }

    public async Task VerifyAsync(HttpClient http, string account, string command, Func<CancellationToken, Task> reportDelivery, CancellationToken ct)
    {
        using var denied = await http.GetAsync($"https://{Sink}.{subdomain}.workers.dev/received", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var reset = await SendAsync(http, HttpMethod.Post, "reset", ct);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        var instance = await RequestAsync(http, ct);
        var url = ApiOrigin + "/_aspire/restart";
        using var forbidden = await http.PostAsync(url, null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(instance, await RequestAsync(http, ct));

        var key = ContainerTelemetry.CreateSecrets(account, Worker, false, null, true, command)[ContainerTelemetry.RestartSecret];
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Guid.NewGuid().ToString("N");
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(key),
            Encoding.UTF8.GetBytes($"{Worker}\n{timestamp}\n{nonce}")));
        async Task<HttpStatusCode> RestartAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("X-Aspire-Timestamp", timestamp);
            request.Headers.Add("X-Aspire-Nonce", nonce);
            request.Headers.Add("X-Aspire-Signature", signature);
            using var result = await http.SendAsync(request, ct);
            return result.StatusCode;
        }
        Assert.Equal(HttpStatusCode.NoContent, await RestartAsync());
        Assert.True(await RestartAsync() is HttpStatusCode.Conflict or HttpStatusCode.Forbidden);
        Assert.NotEqual(instance, await RequestAsync(http, ct));

        Console.WriteLine("Verified signed restart, new startup ID, unsigned rejection and replay rejection.");
        // Cloudflare batches exports for several minutes. The collector was reset after
        // the direct tests, which use a separate synthetic service identity.
        var missing = new HashSet<string>(["api-logs", "api-metrics", "api-traces", "worker-logs", "worker-traces"]);
        for (var attempt = 0; attempt < 72; attempt++)
        {
            await RequestAsync(http, ct);
            using var probe = await http.GetAsync($"https://{app.Name}.{subdomain}.workers.dev/", ct);
            probe.EnsureSuccessStatusCode();
            using var received = await SendAsync(http, HttpMethod.Get, "received", ct);
            received.EnsureSuccessStatusCode();
            missing.ExceptWith(await received.Content.ReadFromJsonAsync<string[]>(ct) ?? []);
            if (missing.Count == 0)
            {
                Console.WriteLine("Dashboard accepted API logs, metrics and traces and native Worker logs and traces.");
                return;
            }
            if (attempt is 11 or 35 or 71)
            {
                Console.WriteLine($"Waiting for {string.Join(", ", missing)}.");
                await reportDelivery(ct);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        Assert.Fail($"No accepted Dashboard traffic observed for {string.Join(", ", missing)}.");
    }

    public async Task<Guid> RequestAsync(HttpClient http, CancellationToken ct)
    {
        Guid instance = default;
        await DashboardProbes.EventuallyAsync(async () =>
        {
            using var response = await http.GetAsync(ApiOrigin + "/traffic", ct);
            return response.StatusCode == HttpStatusCode.OK &&
                Guid.TryParseExact(await response.Content.ReadAsStringAsync(ct), "N", out instance);
        }, "The deployed API did not return its startup identifier.", ct);
        return instance;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"https://{Sink}.{subdomain}.workers.dev/{path}");
        request.Headers.Add("Authorization", Authorization);
        return await http.SendAsync(request, ct);
    }
}
