namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Model;

internal sealed class CloudflareResourceSource : IResourceSource
{
    private readonly HttpClient _http;
    private readonly LiveSettings _settings;
    private readonly TimeProvider _clock;
    private readonly CloudflareReadClient _api;
    private readonly Dictionary<string, DashboardResource> _resources;
    private readonly Dictionary<string, ConsoleLogReader> _logs;
    private readonly SemaphoreSlim _refresh = new(1);
    private readonly SemaphoreSlim _commands = new(1);
    private DateTimeOffset _expires;
    private IReadOnlyList<ResourceSnapshot> _cached = [];

    public CloudflareResourceSource(HttpClient http, LiveSettings settings, TimeProvider clock)
    {
        _http = http;
        _settings = settings;
        _clock = clock;
        _api = new CloudflareReadClient(http, settings, clock);
        _resources = settings.Inventory.Resources.ToDictionary(r => r.Name, StringComparer.Ordinal);
        _logs = _resources.Values.Where(r => (r.Type is "Worker" or "Container") && !string.IsNullOrWhiteSpace(r.CloudflareId))
            .ToDictionary(r => r.Name, r => new ConsoleLogReader(_api, r, settings, clock), StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<ResourceSnapshot>> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        await _refresh.WaitAsync(cancellationToken);
        try
        {
            if (_clock.GetUtcNow() < _expires)
                return _cached;

            var discovery = new ResourceDiscovery(_api, _settings);
            var next = new ResourceSnapshot[_resources.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, next.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                async (index, ct) =>
                {
                    var resource = _settings.Inventory.Resources[index];
                    next[index] = resource.Type is "AzureContainerApp" or "AzureContainerAppEnvironment"
                        ? await AzureContainerAppProbe.InspectAsync(_http, _settings, resource, ct)
                        : await discovery.InspectAsync(resource, ct);
                });
            _cached = next;
            _expires = _clock.GetUtcNow() + _settings.Interval;
            return next;
        }
        finally
        {
            _refresh.Release();
        }
    }

    public async IAsyncEnumerable<ConsoleLine> WatchLogsAsync(string name, bool suppressFollow,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!_logs.TryGetValue(name, out var reader) || string.IsNullOrWhiteSpace(_settings.ReadToken))
            yield break;

        int position = 0;
        do
        {
            foreach (var entry in await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Sequence > position)
                {
                    position = entry.Sequence;
                    yield return entry;
                }
            }
            if (suppressFollow)
                yield break;
            await Task.Delay(_settings.Interval, _clock, cancellationToken);
        } while (true);
    }

    public async Task<bool> ExecuteAsync(string name, string command, CancellationToken cancellationToken)
    {
        if (command != "restart" || _settings.CommandToken is not string token ||
            !_resources.TryGetValue(name, out var resource) || resource.Type != "Container" ||
            resource.CloudflareId is not string worker || !await _commands.WaitAsync(0, cancellationToken))
            return false;
        try
        {
            var snapshot = await GetSnapshotAsync(cancellationToken);
            if (!snapshot.Any(r => r.Name == name && r.Commands.Contains(command)) ||
                await new ResourceDiscovery(_api, _settings).RestartOriginAsync(resource, cancellationToken) is not Uri origin)
                return false;

            // The Worker has only its own derived key. The master key and Cloudflare
            // credentials never travel in the request. Never retry a lifecycle action.
            var timestamp = _clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var nonce = Guid.NewGuid().ToString("N");
            var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes($"{_settings.AccountId}\n{worker}"));
            var data = Encoding.UTF8.GetBytes($"{worker}\n{timestamp}\n{nonce}");
            var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, data));
            using var request = new HttpRequestMessage(HttpMethod.Post, origin);
            request.Headers.Add("X-Aspire-Timestamp", timestamp);
            request.Headers.Add("X-Aspire-Nonce", nonce);
            request.Headers.Add("X-Aspire-Signature", signature);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
                return false;
            await _refresh.WaitAsync(cancellationToken);
            try { _expires = default; }
            finally { _refresh.Release(); }
            return true;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        finally
        {
            _commands.Release();
        }
    }
}
