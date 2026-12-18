using System.Net;
using System.Text;
using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Telemetry;

internal sealed class WorkerSecretHandler : HttpMessageHandler
{
    public string[] Names { get; set; } = [];
    public List<string> Deleted { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Delete)
            Deleted.Add(request.RequestUri!.Segments.Last());
        var json = JsonSerializer.Serialize(new { success = true, result = Names.Select(name => new { name, type = "secret_text" }) });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
