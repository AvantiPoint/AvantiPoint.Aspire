namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using System.Text.Json;
using Model;

// Query Builder is eventually consistent. Pull an overlapping window and deduplicate
// by provider event ID, independent of how many Dashboard sessions follow this stream.
internal sealed class ConsoleLogReader(CloudflareReadClient api, DashboardResource resource,
    LiveSettings settings, TimeProvider clock)
{
    private readonly SemaphoreSlim _refresh = new(1);
    private readonly Queue<ConsoleLine> _entries = new();
    private readonly Queue<string> _recent = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private DateTimeOffset _next;
    private int _sequence;

    public async Task<ConsoleLine[]> ReadAsync(CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if (now >= _next)
            {
                await ReadWindowAsync(now, ct);
                _next = now + settings.Interval;
            }
            return _entries.Where(line => line.Timestamp >= now.AddMinutes(-10)).ToArray();
        }
        finally
        {
            _refresh.Release();
        }
    }

    private async Task ReadWindowAsync(DateTimeOffset now, CancellationToken ct)
    {
        var services = new HashSet<string>(StringComparer.Ordinal) { resource.CloudflareId! };
        if (resource.Type == "Container" && resource.Properties.TryGetValue("containerApplication", out var app))
            services.Add(app);

        var query = new
        {
            queryId = "aspire-resource-console",
            view = "events",
            dry = true,
            limit = 250,
            timeframe = new { from = now.AddMinutes(-10).ToUnixTimeMilliseconds(), to = now.ToUnixTimeMilliseconds() },
            parameters = new
            {
                filterCombination = "or",
                filters = services.Select(value => new { key = "$metadata.service", type = "string", operation = "in", value })
            }
        };
        var result = await api.ReadAsync("workers/observability/telemetry/query", ct, query);
        var events = result.Field("events").Field("events");
        if (events.ValueKind != JsonValueKind.Array)
            return;

        foreach (var entry in events.EnumerateArray().OrderBy(e => Timestamp(e)))
        {
            var metadata = entry.Field("$metadata");
            var script = entry.Field("$workers").Text("scriptName");
            if (metadata.Text("service") is not string service || !services.Contains(service) ||
                (script is not null && script != resource.CloudflareId) ||
                (script is null && entry.Field("$containers").ValueKind != JsonValueKind.Object) ||
                metadata.Text("id") is not string id || id.Length is 0 or > 256 ||
                Timestamp(entry) is not long ms || ms < query.timeframe.from || ms > query.timeframe.to ||
                metadata.Text("message") is not string message || !_seen.Add(id))
                continue;

            var error = metadata.Text("level") is "error" or "fatal";
            _entries.Enqueue(new ConsoleLine(Redaction.Scrub(message, settings), error,
                DateTimeOffset.FromUnixTimeMilliseconds(ms)) { Sequence = ++_sequence });
            _recent.Enqueue(id);
            if (_recent.Count > 2000)
                _seen.Remove(_recent.Dequeue());
            if (_entries.Count > 500)
                _entries.Dequeue();
        }
    }

    private static long? Timestamp(JsonElement e)
        => e.Field("timestamp") is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var value) ? value : null;
}
