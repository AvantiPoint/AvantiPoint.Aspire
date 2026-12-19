using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Access;

internal sealed class AccessApiHandler : HttpMessageHandler
{
    public const string Account = "1234567890abcdef1234567890abcdef";
    public JsonObject? App { get; set; }
    public JsonArray Unmanaged { get; } = [];
    public bool HasIdp { get; set; } = true;
    public bool AccountToken { get; set; }
    public bool ChangeHostnameOnRead { get; set; }
    public bool SimulateMissingMembership { get; set; }
    public bool FailRevocation { get; set; }
    public bool RejectRevocation { get; set; }
    public bool FailAllowUpdate { get; set; }
    public bool WeakenBlock { get; set; }
    public bool ChangeHostnameAfterRevocation { get; set; }
    public string TeamDomain { get; set; } = "team.cloudflareaccess.com";
    public List<string> Writes { get; } = [];
    public int UserRequests { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath.Replace($"/client/v4/accounts/{Account}/access/", "").Replace("/client/v4/", "");
        var call = $"{request.Method} {path}";
        if (request.Method != HttpMethod.Get)
            Writes.Add(call);
        switch (call)
        {
            case "GET user":
                UserRequests++;
                if (AccountToken)
                    return new(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { success = false }) };
                return Ok(new { id = "human", email = "Admin@Example.com", suspended = false });
            case "GET organizations":
                return Ok(new { auth_domain = TeamDomain });
            case "GET identity_providers":
                return Ok(HasIdp ? new[] { new { type = "cloudflare", id = "provider" } } : []);
            case "POST identity_providers":
                var provider = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                if (provider["config"]!["restrict_to_account_members"]!.GetValue<bool>() != true)
                    throw new InvalidOperationException("The created provider must restrict membership.");
                HasIdp = true;
                return Ok(new { type = "cloudflare", id = "provider" });
            case "GET apps":
                var page = request.RequestUri.Query.Contains("page=2&", StringComparison.Ordinal) ? 2 : 1;
                return Ok(Unmanaged.Append(App).Where(item => item is not null).Skip((page - 1) * 20).Take(20));
            case "POST apps":
            case "PUT apps/app":
                var next = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                var decision = next["policies"]![0]!["decision"]!.GetValue<string>();
                if (FailAllowUpdate && decision == "allow" && request.Method == HttpMethod.Put)
                    return new(HttpStatusCode.Forbidden);
                if (WeakenBlock && decision == "deny")
                    next["policies"]![0]!["include"] = new JsonArray();
                App = next;
                App["id"] = "app";
                App["aud"] = "audience";
                if (SimulateMissingMembership)
                    App["policies"]![0]!["require"]!.AsArray().RemoveAt(1);
                return Ok(App);
            case "GET apps/app":
                if (ChangeHostnameOnRead) App!["domain"] = "other.example.org";
                return Ok(App!);
            case "GET apps/app/policies":
                return Ok(App!["policies"]!);
            case "POST apps/app/revoke_tokens":
                if (FailRevocation)
                    return new(HttpStatusCode.ServiceUnavailable);
                if (ChangeHostnameAfterRevocation)
                    App!["domain"] = "other.example.org";
                return new(HttpStatusCode.Accepted)
                {
                    Content = JsonContent.Create(new { success = !RejectRevocation, result = (object?)null })
                };
            case "DELETE apps/app":
                App = null;
                return Ok(new { id = "app" });
            default:
                throw new InvalidOperationException($"Unexpected request {call}.");
        }
    }

    private static HttpResponseMessage Ok(object result) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, result }) };
}
