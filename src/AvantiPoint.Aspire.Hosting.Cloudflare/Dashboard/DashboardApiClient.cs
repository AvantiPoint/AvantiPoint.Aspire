using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;

/// <summary>Cloudflare control plane calls. Never include response bodies or authorization in diagnostics.</summary>
internal sealed class DashboardApiClient(HttpClient http, string apiToken)
{
    public async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, bool allowNotFound = false)
    {
        if (http.BaseAddress is null || !Uri.TryCreate(http.BaseAddress, path, out var uri) ||
            !http.BaseAddress.IsBaseOf(uri) || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("Expected a relative Cloudflare API path.");

        // Creating resources must be retried through ownership reconciliation, never blindly replayed.
        bool idempotent = method == HttpMethod.Get || method == HttpMethod.Put || method == HttpMethod.Delete;
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
            if (body is not null) request.Content = JsonContent.Create(body);
            var delay = TimeSpan.FromMilliseconds((300 << attempt) + Random.Shared.Next(200));
            try
            {
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
                if (response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0) return default;
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
                    var root = json.RootElement;
                    if (root.TryGetProperty("success", out var success) && success.ValueKind != JsonValueKind.True)
                        throw new InvalidOperationException("Cloudflare rejected the Dashboard operation. Check token scopes and account configuration.");
                    return root.TryGetProperty("result", out var result) ? result.Clone() : root.Clone();
                }
                if (attempt >= 3 || !(response.StatusCode == HttpStatusCode.TooManyRequests ||
                    idempotent && ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)))
                    throw new InvalidOperationException($"Cloudflare Dashboard {method} operation failed (HTTP {(int)response.StatusCode}). Check account, permissions and ownership before retrying.");
                var retry = response.Headers.RetryAfter;
                var wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.FromSeconds(60))
                    throw new InvalidOperationException("Cloudflare rate limit reached. Retry this deployment later.");
                if (wait > delay) delay = wait.Value;
            }
            catch (HttpRequestException) when (idempotent && attempt < 3) { }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && idempotent && attempt < 3) { }
            catch (JsonException)
            {
                throw new InvalidOperationException("Cloudflare returned an invalid Dashboard API response.");
            }
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }
}
