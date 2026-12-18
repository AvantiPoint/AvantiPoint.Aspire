namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

// The only outbound path for the read credential. Callers use fixed API routes
// and escaped resource identifiers from the deployment, never URLs from users.
internal sealed class CloudflareReadClient(HttpClient http, LiveSettings settings, TimeProvider clock)
{
    private readonly SemaphoreSlim _throttle = new(1);
    private DateTimeOffset _nextRequest;

    internal async Task<JsonElement> ReadAsync(string route, CancellationToken ct, object? query = null)
    {
        if (string.IsNullOrWhiteSpace(settings.ReadToken))
            return default;
        var url = $"https://api.cloudflare.com/client/v4/accounts/{settings.AccountId}/{route}";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await _throttle.WaitAsync(ct);
            try
            {
                var delay = _nextRequest - clock.GetUtcNow();
                if (delay > TimeSpan.FromSeconds(4))
                    return default;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, clock, ct);
                _nextRequest = clock.GetUtcNow().AddMilliseconds(300);
            }
            finally
            {
                _throttle.Release();
            }

            try
            {
                using var request = new HttpRequestMessage(query is null ? HttpMethod.Get : HttpMethod.Post, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ReadToken);
                if (query is not null)
                    request.Content = JsonContent.Create(query);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var response = await http.SendAsync(request, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token),
                        cancellationToken: timeout.Token);
                    var envelope = json.RootElement;
                    return envelope.Field("success").ValueKind == JsonValueKind.True
                        ? envelope.Field("result").Clone() : default;
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    var retry = response.Headers.RetryAfter;
                    var wait = retry?.Delta ?? retry?.Date - clock.GetUtcNow() ?? TimeSpan.FromSeconds(1 << attempt);
                    await _throttle.WaitAsync(ct);
                    try
                    {
                        var until = clock.GetUtcNow() + wait;
                        if (until > _nextRequest)
                            _nextRequest = until;
                    }
                    finally
                    {
                        _throttle.Release();
                    }
                }
                else return default;
            }
            catch (JsonException) { return default; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            if (attempt < 2)
                await Task.Delay(TimeSpan.FromMilliseconds((250 << attempt) + Random.Shared.Next(200)), clock, ct);
        }
        return default;
    }
}
