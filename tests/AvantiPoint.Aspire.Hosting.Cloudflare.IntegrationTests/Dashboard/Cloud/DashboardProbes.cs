using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

internal static class DashboardProbes
{
    public static async Task VerifyAsync(HttpClient http, string browser, string ingestion, string probe,
        string service, string key, CancellationToken ct)
    {
        await EventuallyAsync(async () =>
        {
            using var response = await http.GetAsync(probe, ct);
            return response.StatusCode == HttpStatusCode.OK && await response.Content.ReadAsStringAsync(ct) == "Dashboard isolated probe";
        }, "Deployed Worker did not serve the test request.", ct);

        foreach (var path in new[] { "/", "/resources", "/_framework/blazor.web.js", "/_blazor", "/api/resources" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{browser}{path}");
            request.Headers.Accept.ParseAdd("text/html");
            if (path == "/_blazor")
            {
                request.Headers.Connection.Add("Upgrade");
                request.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
                request.Headers.Add("Origin", $"https://{browser}");
                request.Headers.Add("Sec-WebSocket-Version", "13");
                request.Headers.Add("Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
            }
            if (path == "/api/resources")
            {
                request.Headers.Add("Cf-Access-Jwt-Assertion", "invalid.invalid.invalid");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }
            using var response = await http.SendAsync(request, ct);
            var location = response.Headers.Location;
            var login = (int)response.StatusCode is >= 300 and < 400
                && location is { IsAbsoluteUri: true, Scheme: "https" }
                && location.Host.EndsWith(".cloudflareaccess.com", StringComparison.OrdinalIgnoreCase);
            if (!login && response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized))
                throw new InvalidOperationException($"Access denial expected for {path}. Received HTTP {(int)response.StatusCode}.");
        }

        using var probeRoot = await http.GetAsync(ingestion, ct);
        if (probeRoot.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException("The OTLP facade exposed an unexpected browser route.");

        foreach (var (signal, bytes) in new DashboardOtlpSample(service).Signals())
            await SendSignalAsync(signal, bytes);

        async Task SendSignalAsync(string signal, byte[] bytes)
        {
            using var denied = await PostAsync("invalid");
            if (denied.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                throw new InvalidOperationException($"OTLP {signal} did not reject an invalid credential.");
            await EventuallyAsync(async () =>
            {
                using var result = await PostAsync(key);
                if (result.StatusCode != HttpStatusCode.OK) return false;
                using var document = JsonDocument.Parse(await result.Content.ReadAsStreamAsync(ct));
                return !document.RootElement.TryGetProperty("partialSuccess", out var partial) ||
                    !partial.EnumerateObject().Any(field => field.Name.StartsWith("rejected", StringComparison.Ordinal) && field.Value.ToString() != "0");
            }, $"OTLP {signal} export was not accepted.", ct);

            async Task<HttpResponseMessage> PostAsync(string credential)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{ingestion}/v1/{signal}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return await http.SendAsync(request, ct);
            }
        }
    }

    internal static async Task EventuallyAsync(Func<Task<bool>> check, string error, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (await check()) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        throw new InvalidOperationException(error);
    }
}
