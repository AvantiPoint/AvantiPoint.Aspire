using System.Security.Cryptography;
using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard;

/// <summary>Correlated OTLP/HTTP JSON for one service and one observation window.</summary>
internal sealed class DashboardOtlpSample(string service)
{
    public const string Message = "Cloudflare Dashboard integration";
    public const string SpanName = "dashboard-probe";
    public const string Meter = "DashboardProbe";
    public const string Instrument = "dashboard.probe";
    public string TraceId { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    public string SpanId { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    public IEnumerable<(string Signal, byte[] Payload)> Signals()
    {
        var resource = new { attributes = new[] { new { key = "service.name", value = new { stringValue = service } } } };
        var scope = new { name = Meter };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
        var span = new
        {
            traceId = TraceId, spanId = SpanId, name = SpanName, kind = 2,
            startTimeUnixNano = (now - 1_000_000).ToString(), endTimeUnixNano = now.ToString()
        };
        var log = new
        {
            traceId = TraceId, spanId = SpanId, timeUnixNano = now.ToString(),
            severityNumber = 9, body = new { stringValue = Message }
        };
        // Keep both observations in completed windows. An omitted first start time
        // makes older Dashboards fill the whole visible range from the Unix epoch.
        var metricStart = (now - 25_000_000_000).ToString();
        var metric = new
        {
            name = Instrument,
            gauge = new
            {
                dataPoints = new[]
                {
                    new { startTimeUnixNano = metricStart, timeUnixNano = (now - 15_000_000_000).ToString(), asDouble = 1d },
                    new { startTimeUnixNano = metricStart, timeUnixNano = (now - 5_000_000_000).ToString(), asDouble = 42.375 }
                }
            }
        };

        yield return ("traces", JsonSerializer.SerializeToUtf8Bytes(new
        {
            resourceSpans = new[] { new { resource, scopeSpans = new[] { new { scope, spans = new[] { span } } } } }
        }));
        yield return ("logs", JsonSerializer.SerializeToUtf8Bytes(new
        {
            resourceLogs = new[] { new { resource, scopeLogs = new[] { new { scope, logRecords = new[] { log } } } } }
        }));
        yield return ("metrics", JsonSerializer.SerializeToUtf8Bytes(new
        {
            resourceMetrics = new[] { new { resource, scopeMetrics = new[] { new { scope, metrics = new[] { metric } } } } }
        }));
    }
}
