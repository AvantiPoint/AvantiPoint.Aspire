using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Exports;

internal sealed class ObservabilityHandler : HttpMessageHandler
{
    public List<JsonObject> Destinations { get; } = [];
    public List<string> Requests { get; } = [];
    public JsonObject Worker { get; } = JsonNode.Parse("""
        {
          "name":"app", "logpush":true, "tags":["user-tag"], "tail_consumers":[],
          "subdomain":{"enabled":false,"previews_enabled":false},
          "previews_base_config":{"env":{"PRIVATE":"should-never-be-sent"}},
          "observability":{"logs":{"enabled":true,"head_sampling_rate":0.2,"destinations":["existing"]},
                           "traces":{"enabled":false,"persist":false}}
        }
        """)!.AsObject();
    public HttpStatusCode AnonymousStatus { get; set; } = HttpStatusCode.Unauthorized;
    public int AuthenticatedProbes { get; private set; }
    public bool FailCreateTrace { get; set; }
    public bool WorkerDeleted { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        const string collection = "/accounts/account/workers/observability/destinations";
        var url = request.RequestUri!;
        var path = url.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
        if (url.Host == "test-otlp.example.com")
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            Assert.Empty(body![path == "/v1/logs" ? "resourceLogs" : "resourceSpans"]!.AsArray());
            if (request.Headers.Authorization is null) return new HttpResponseMessage(AnonymousStatus);
            Assert.StartsWith("Bearer ingestion-secret", request.Headers.Authorization.ToString());
            AuthenticatedProbes++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { }) };
        }
        Requests.Add($"{request.Method} {path}");
        if (path == collection && request.Method == HttpMethod.Get)
        {
            Assert.Contains("perPage=50", url.Query);
            return Reply(Destinations);
        }
        if (path == collection && request.Method == HttpMethod.Post)
        {
            var name = body!["name"]!.GetValue<string>();
            Assert.True(body["skipPreflightCheck"]!.GetValue<bool>());
            Assert.DoesNotContain(Destinations, d => d["name"]!.GetValue<string>() == name);
            if (FailCreateTrace && name.EndsWith("-traces", StringComparison.Ordinal))
                return Failure(HttpStatusCode.BadRequest);
            body["slug"] = $"generated-{Destinations.Count}";
            body["scripts"] = new JsonArray();
            Destinations.Add(body);
            return Reply(body, HttpStatusCode.Created);
        }
        if (path.StartsWith(collection + "/", StringComparison.Ordinal))
        {
            var destination = Destinations.Single(d => d["slug"]!.GetValue<string>() == path.Split('/')[^1]);
            if (request.Method == HttpMethod.Delete)
            {
                Destinations.Remove(destination);
                return Reply(new { });
            }
            Assert.Equal(HttpMethod.Patch, request.Method);
            var config = body!["configuration"]!;
            Assert.True(config["replaceHeaders"]!.GetValue<bool>());
            Assert.Null(config["logpushDataset"]);
            destination["configuration"]!["headers"] = config["headers"]!.DeepClone();
            return Reply(destination);
        }

        Assert.Equal(request.Method == HttpMethod.Patch
            ? "/accounts/account/workers/scripts/app/script-settings"
            : "/accounts/account/workers/workers/app", path);
        if (WorkerDeleted)
            return Failure(HttpStatusCode.NotFound);
        if (request.Method == HttpMethod.Patch)
        {
            Assert.Equal("observability", Assert.Single(body!).Key);
            Assert.DoesNotContain("should-never-be-sent", body!.ToJsonString());
            Assert.DoesNotContain("ingestion-secret", body.ToJsonString());
            Worker["observability"] = body["observability"]!.DeepClone();
        }
        else
        {
            Assert.Equal(HttpMethod.Get, request.Method);
        }
        return Reply(Worker);
    }

    private static HttpResponseMessage Reply(object result, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = JsonContent.Create(new { success = true, result }) };

    private static HttpResponseMessage Failure(HttpStatusCode status)
        => new(status) { Content = JsonContent.Create(new { success = false, errors = new[] { new { code = 1, message = "ingestion-secret" } } }) };
}
